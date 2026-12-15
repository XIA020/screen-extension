using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using TabletDisplay;

internal static class PanelHttpChecks
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.NonPublic;
    private const string Key = "local-http-fixture";

    private static void Main()
    {
        CheckAudioComConcurrency();
        int port;
        var portProbe = new TcpListener(IPAddress.Loopback, 0);
        portProbe.Start();
        try { port = ((IPEndPoint)portProbe.LocalEndpoint).Port; }
        finally { portProbe.Stop(); }

        string authority = "127.0.0.1:" + port;
        string url = "http://" + authority + "/";
        // Skip the tray, timers, and managed display setup. Exercise the real HTTP dispatcher.
        var panel = (ControlPanel)FormatterServices.GetUninitializedObject(typeof(ControlPanel));
        var requestErrors = new List<string>();
        ControlPanel.RequestLogFixture = requestErrors.Add;
        typeof(ControlPanel).GetField("panelAuthority", Members).SetValue(panel, authority);
        typeof(ControlPanel).GetField("token", Members).SetValue(panel, Key);
        var respond = (Action<HttpListenerContext, long>)Delegate.CreateDelegate(
            typeof(Action<HttpListenerContext, long>), panel, typeof(ControlPanel).GetMethod("Respond", Members));
        using (var listener = new HttpListener())
        {
            listener.Prefixes.Add(url);
            listener.Start();
            Action<string, string, int, string, string> check = (route, method, status, code, message) =>
                Check(listener, respond, url + route, method, status, code, message);
            string connect = "devices/connect?key=" + Key + "&id=";
            check("devices/connect?key=stale&id=ignored", "POST", 403, "session_expired", "系统托盘");
            check(connect + "bad-id", "POST", 400, "invalid_request", "请求参数");
            check("missing?key=" + Key, "GET", 404, "not_found", "没有找到");
            Guid id = Guid.NewGuid();
            ControlPanel.DisplayProcessFixture = start => start.FileName =
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "missing-" + Guid.NewGuid().ToString("N") + ".exe");
            var prepare = typeof(ControlPanel).GetMethod("ExecuteDisplayScript", BindingFlags.Static | BindingFlags.NonPublic);
            panel.ConnectFixture = _ => {
                try { prepare.Invoke(null, new object[] { "launch.ps1", "-PrepareDisplay" }); }
                catch (TargetInvocationException error) { throw error.InnerException; }
                throw new InvalidOperationException("Fixture executable unexpectedly ran.");
            };
            check(connect + id, "POST", 500, "internal_error", "无法启动显示准备程序");
            Assert(requestErrors.Any(error => error == "display preparation failed: Win32Exception"),
                "display preparation failure logs only to the HTTP fixture");
            ControlPanel.DisplayProcessFixture = null;
            panel.ConnectFixture = _ => { throw new Exception("private-fixture-detail"); };
            check(connect + id, "POST", 500, "internal_error", "处理请求时出错");

            typeof(ControlPanel).GetField("connectLifecycle", Members).SetValue(panel, new object());
            typeof(ControlPanel).GetField("displayLifecycle", Members).SetValue(panel, new object());
            typeof(ControlPanel).GetField("panelAge", Members).SetValue(panel, null);
            typeof(ControlPanel).GetField("displayPreparationUntil", Members).SetValue(panel, 0L);
            var orphanOwner = (CameraPreview)FormatterServices.GetUninitializedObject(typeof(CameraPreview));
            typeof(CameraPreview).GetField("controlLock", Members).SetValue(orphanOwner, new object());
            var orphanSessionsField = typeof(CameraPreview).GetField("sessions", Members);
            orphanSessionsField.SetValue(orphanOwner, Array.CreateInstance(orphanSessionsField.FieldType.GetElementType(), 2));
            typeof(ControlPanel).GetField("owner", Members).SetValue(panel, orphanOwner);
            typeof(ControlPanel).GetField("nearby", Members).SetValue(panel, new NearbyDevices());
            typeof(ControlPanel).GetField("audioFollowLock", Members).SetValue(panel, new object());
            typeof(ControlPanel).GetField("audioFollow", Members).SetValue(panel, new AudioFollowDisplay(
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "fixture-audio.json"), null, null, () => null,
                () => AudioDefaultEndpoints.RoutingCandidates(AudioDefaultEndpoints.ActiveEndpoints())
                    .Select(endpoint => endpoint.Id).FirstOrDefault(AudioFollowDisplay.EndpointReady)));
            for (int poll = 0; poll < 3; poll++)
                CheckWithOrigin(listener, respond, url + "audio-mode?key=" + Key, "GET", null, 200, null, null, "liveAvailable");
            Assert(!requestErrors.Any(error => error.Contains("InvalidCastException")), "audio polling records no COM cast failure");
            panel.RetainedTargetFixture = () => null;
            panel.RemoveOrphanedTargetsFixture = (retained, isProtected, recovery, expected) => { throw new Win32Exception(87); };
            CheckWithOrigin(listener, respond, url + "displays/orphans/cleanup?key=" + Key, "POST", "http://" + authority,
                500, "display_config_error_87", "Win32 错误码 87");
            panel.RemoveOrphanedTargetsFixture = null;

            string pair = "pair?key=" + Key;
            panel.PairingFixture = () => Tuple.Create(200, "application/json", "");
            check(pair, "GET", 502, "pairing_upstream_invalid", "有效的配对结果");
            panel.PairingFixture = () => Tuple.Create(200, "text/html", "<html>private-fixture-detail</html>");
            check(pair, "GET", 502, "pairing_upstream_invalid", "有效的配对结果");
            panel.PairingFixture = () => Tuple.Create(401, "application/json", "");
            check(pair, "GET", 502, "pairing_auth_required", "配对授权");
            panel.PairingFixture = () => Tuple.Create(401, "application/json", "{\"status\":false}");
            check(pair, "GET", 401, "pairing_auth_required", "配对授权");
            panel.PairingFixture = () => Tuple.Create(503, "application/json", "");
            check(pair, "GET", 502, "pairing_upstream_invalid", "有效的配对结果");
            panel.PairingFixture = () => Tuple.Create(200, "application/json", "{\"pairings\":[]}");
            check(pair, "GET", 200, null, null);

            var nearby = new NearbyDevices();
            var found = (Dictionary<Guid, NearbyDevices.Device>)typeof(NearbyDevices).GetField("found", Members).GetValue(nearby);
            found.Add(id, new NearbyDevices.Device { id = id.ToString("D"), Address = IPAddress.Loopback, LocalAddress = IPAddress.Loopback });
            // A bound UDP peer accepts datagrams and deliberately sends no answer.
            using (var silentDevice = new UdpClient(AddressFamily.InterNetwork))
            {
                silentDevice.ExclusiveAddressUse = true;
                int discoveryPort = (int)typeof(NearbyDevices).GetField("Port", BindingFlags.Static | BindingFlags.NonPublic).GetRawConstantValue();
                silentDevice.Client.Bind(new IPEndPoint(IPAddress.Loopback, discoveryPort));
                panel.ConnectFixture = device => nearby.Connect(device, slot => false, slot => false, slot => Guid.NewGuid());
                check(connect + id, "POST", 409, "device_action_conflict", "设备暂时无法接收连接");
                if (silentDevice.Available == 0) throw new Exception("The UDP fixture did not receive a probe.");
            }
        }
        CheckExitCleanup();
    }

    private static void CheckAudioComConcurrency()
    {
        var renderIds = AudioDefaultEndpoints.ActiveEndpoints().Where(endpoint =>
            endpoint.Flow == 0 && AudioFollowDisplay.ValidEndpoint(endpoint.Id)).Select(endpoint => endpoint.Id).ToArray();
        if (renderIds.Length == 0)
            renderIds = new[] { "{0.0.0.00000000}." + Guid.NewGuid().ToString("B") };
        Parallel.For(0, 500, index =>
        {
            AudioDefaultEndpoints.ActiveEndpoints();
            AudioFollowDisplay.EndpointReady(renderIds[index % renderIds.Length]);
        });
        Assert(true, "concurrent MMDevice enumeration and readiness share one COM coclass");
    }

    private static ControlPanel CreateExitFixturePanel(out Array sessions)
    {
        var panel = (ControlPanel)FormatterServices.GetUninitializedObject(typeof(ControlPanel));
        typeof(ControlPanel).GetField("connectLifecycle", Members).SetValue(panel, new object());
        typeof(ControlPanel).GetField("displayLifecycle", Members).SetValue(panel, new object());
        typeof(ControlPanel).GetField("panelPageLock", Members).SetValue(panel, new object());
        typeof(ControlPanel).GetField("audioFollowLock", Members).SetValue(panel, new object());
        typeof(ControlPanel).GetField("panelAge", Members).SetValue(panel, Stopwatch.StartNew());
        typeof(ControlPanel).GetField("displayPreparationUntil", Members).SetValue(panel, Stopwatch.GetTimestamp() + 15 * Stopwatch.Frequency);
        typeof(ControlPanel).GetField("nearby", Members).SetValue(panel, new NearbyDevices());
        var owner = (CameraPreview)FormatterServices.GetUninitializedObject(typeof(CameraPreview));
        typeof(CameraPreview).GetField("controlLock", Members).SetValue(owner, new object());
        var sessionsField = typeof(CameraPreview).GetField("sessions", Members);
        sessions = Array.CreateInstance(sessionsField.FieldType.GetElementType(), 2);
        sessionsField.SetValue(owner, sessions);
        typeof(ControlPanel).GetField("owner", Members).SetValue(panel, owner);
        return panel;
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception("FAIL " + message);
        Console.WriteLine("PASS " + message);
    }

    private static void CheckExitCleanup()
    {
        var publicRemove = typeof(DisplayPaths).GetMethod("RemoveOrphanedTargets", BindingFlags.Public | BindingFlags.Static);
        Assert(publicRemove != null && publicRemove.GetParameters().Length == 4,
            "DisplayPaths.RemoveOrphanedTargets is public static with 4 parameters");

        // Physical primary safety redline on DisplayPaths.RemovableOrphanedTargets
        var primarySrc = new DisplayPaths.DesktopSource { Name = "DISPLAY1", X = 0, Y = 0, Width = 1920, Height = 1080 };
        var v1Src = new DisplayPaths.DesktopSource { Name = "DISPLAY2", X = 1920, Y = 0, Width = 1920, Height = 1080 };
        var v2Src = new DisplayPaths.DesktopSource { Name = "DISPLAY3", X = 3840, Y = 0, Width = 1920, Height = 1080 };
        var physPrimary = new DisplayPaths.DesktopTarget { Key = "p:1", SourceName = primarySrc.Name, PrimarySource = true, DevicePath = @"\\?\DISPLAY#PHY" };
        var mtt1 = new DisplayPaths.DesktopTarget { Key = "m:1", SourceName = v1Src.Name, Mtt = true };
        var mtt2 = new DisplayPaths.DesktopTarget { Key = "m:2", SourceName = v2Src.Name, Mtt = true };
        var safeLayout = new DisplayPaths.DesktopLayout(new[] { primarySrc, v1Src, v2Src }, new[] { physPrimary, mtt1, mtt2 }, "safe");
        var removable = DisplayPaths.RemovableOrphanedTargets(safeLayout, false, null);
        Assert(removable.Length == 2 && removable.Contains(mtt1) && removable.Contains(mtt2) && !removable.Contains(physPrimary),
            "exit cleanup removes all non-primary MttVDD displays while preserving physical primary");
        var mttPrimary = new DisplayPaths.DesktopTarget { Key = "m:0", SourceName = primarySrc.Name, Mtt = true, PrimarySource = true, DevicePath = @"\\?\DISPLAY#MTT" };
        var noPhysicalLayout = new DisplayPaths.DesktopLayout(new[] { primarySrc, v1Src }, new[] { mttPrimary, mtt1 }, "unsafe");
        Assert(DisplayPaths.RemovableOrphanedTargets(noPhysicalLayout, false, null).Length == 0,
            "physical primary redline blocks cleanup when no non-virtual primary monitor exists");

        // 1. Startup < 8s + preparation protection + active session + retained target
        Array sessions;
        var panel = CreateExitFixturePanel(out sessions);
        var runAdapterTask = typeof(ControlPanel).GetMethod("RunMttAdapterTask", Members);
        int staleTaskCalls = 0;
        panel.MttAdapterTaskFixture = enable => { staleTaskCalls++; return true; };
        typeof(ControlPanel).GetField("mttTasksUnbound", Members).SetValue(panel, true);
        Assert(!(bool)runAdapterTask.Invoke(panel, new object[] { false }) &&
            !(bool)runAdapterTask.Invoke(panel, new object[] { true }) && staleTaskCalls == 0,
            "ambiguous adapter binding suppresses stale scheduled tasks");
        var sessionType = sessions.GetType().GetElementType();
        var activeSession = Activator.CreateInstance(sessionType, true);
        sessionType.GetField("Remote").SetValue(activeSession, true);
        sessions.SetValue(activeSession, 0);
        typeof(ControlPanel).GetField("idleCleanupActive", Members).SetValue(panel, true);
        panel.RetainedTargetFixture = () => "retained-target";
        int removeCalls = 0;
        string seenRetained = "unset";
        bool seenProtected = true;
        bool seenRecovery = false;
        panel.RemoveOrphanedTargetsFixture = (retained, isProtected, recovery, expected) =>
        {
            removeCalls++;
            seenRetained = retained;
            seenProtected = isProtected();
            seenRecovery = recovery != null;
            return 2;
        };
        var orphanProtected = typeof(ControlPanel).GetMethod("OrphanCleanupProtected", Members);
        var cleanOrphaned = typeof(ControlPanel).GetMethod("CleanOrphanedDisplays", Members);
        Assert((bool)orphanProtected.Invoke(panel, new object[] { false }),
            "non-exit orphan cleanup stays protected during <8s startup and active session");
        Assert(!(bool)orphanProtected.Invoke(panel, new object[] { true }),
            "exit orphan cleanup bypasses <8s startup, preparation window, and active stream protection");
        Assert((int)cleanOrphaned.Invoke(panel, new object[] { false, null }) == -1 && removeCalls == 0,
            "non-exit CleanOrphanedDisplays defers while protected");
        Assert((int)cleanOrphaned.Invoke(panel, new object[] { true, null }) == 2 && removeCalls == 1 &&
            seenRetained == null && !seenProtected && seenRecovery,
            "exit CleanOrphanedDisplays ignores retained target and invokes window recovery");

        // 2. Full Dispose() with active slot 1 & 2, ordinary secondary runtime, <8s startup, retained target
        var events = new List<string>();
        var slot1Session = new object();
        var slot2Session = new object();
        int slot1Polls = 0;
        var disposePanel = CreateExitFixturePanel(out sessions);
        disposePanel.DeviceStateFixture = slot => slot == 1
            ? new CameraPreview.DeviceState { Available = true, Id = "dev-1", CanDisconnect = true, Session = slot1Session }
            : new CameraPreview.DeviceState { Available = true, Id = "dev-2", CanDisconnect = true, Session = slot2Session };
        disposePanel.DisconnectFixture = (slot, id, session) =>
        {
            bool match = (slot == 1 && id == "dev-1" && ReferenceEquals(session, slot1Session)) ||
                (slot == 2 && id == "dev-2" && ReferenceEquals(session, slot2Session));
            events.Add("disconnect:" + slot + ":" + match);
            return true;
        };
        disposePanel.SlotOccupiedFixture = slot => slot == 1 && ++slot1Polls == 1;
        disposePanel.HasSecondaryRuntimeFixture = () => true;
        disposePanel.SecondaryAudioEndpointFixture = () => null;
        disposePanel.HasPrimaryIdentityFixture = () => false;
        disposePanel.RetainedTargetFixture = () => "retained-slot2";
        int scriptTimeout = 0;
        string scriptArgs = null;
        disposePanel.ExitScriptFixture = (args, timeout) =>
        {
            scriptArgs = args;
            scriptTimeout = timeout;
            events.Add("secondary:" + args);
        };
        disposePanel.RemoveOrphanedTargetsFixture = (retained, isProtected, recovery, expected) =>
        {
            events.Add("remove:" + (retained ?? "null") + ":" + isProtected() + ":" + (recovery != null));
            return 2;
        };
        disposePanel.Dispose();
        Assert(events.Count == 4 &&
            events[0] == "disconnect:1:True" &&
            events[1] == "disconnect:2:True" &&
            events[2] == "secondary:-Stop -KeepDisplay" &&
            events[3] == "remove:null:False:True" &&
            scriptArgs == "-Stop -KeepDisplay" && scriptTimeout > 0 && scriptTimeout <= 15000 && slot1Polls >= 2,
            "Dispose disconnects slots 1 & 2, stops ordinary secondary host without -IfIdle, and cleans all virtual displays");

        // 3. Full Dispose() with capture host audioEndpoint + idle MttVDD adapter standby disable
        var captureScripts = new List<string>();
        int captureRemoveCalls = 0;
        var adapterCalls = new List<bool>();
        var capturePanel = CreateExitFixturePanel(out sessions);
        capturePanel.HasSecondaryRuntimeFixture = () => true;
        capturePanel.SecondaryAudioEndpointFixture = () => "{0.0.0.00000000}.{11111111-2222-3333-4444-555555555555}";
        capturePanel.HasPrimaryIdentityFixture = () => true;
        capturePanel.ExitScriptFixture = (args, timeout) => captureScripts.Add(args);
        capturePanel.RemoveOrphanedTargetsFixture = (retained, isProtected, recovery, expected) => { captureRemoveCalls++; return 1; };
        capturePanel.MttAdapterTaskFixture = enable => { adapterCalls.Add(enable); return true; };
        capturePanel.Dispose();
        Assert(captureScripts.Count == 1 &&
            captureScripts[0].StartsWith("-StopCaptureOnExit -KeepDisplay -IdentityOwnerPid ", StringComparison.Ordinal) &&
            captureScripts[0].Contains(" -IdentityOwnerStarted ") &&
            !captureScripts[0].Contains("-IfIdle") &&
            captureRemoveCalls == 1 &&
            adapterCalls.Count == 1 && !adapterCalls[0],
            "Dispose stops capture host, cleans orphaned targets, and disables idle MttVDD adapter");

        // 4. Dispose() skips secondary script when absent and swallows cleanup exceptions
        int absentScripts = 0;
        int failingRemoveCalls = 0;
        var resilientPanel = CreateExitFixturePanel(out sessions);
        resilientPanel.HasSecondaryRuntimeFixture = () => false;
        resilientPanel.HasPrimaryIdentityFixture = () => false;
        resilientPanel.ExitScriptFixture = (args, timeout) => absentScripts++;
        resilientPanel.RemoveOrphanedTargetsFixture = (retained, isProtected, recovery, expected) =>
        {
            failingRemoveCalls++;
            throw new Win32Exception(5);
        };
        resilientPanel.Dispose();
        Assert(absentScripts == 0 && failingRemoveCalls == 1,
            "Dispose skips secondary script when absent and absorbs display cleanup exceptions safely");
    }

    private static void Check(HttpListener listener, Action<HttpListenerContext, long> respond,
        string url, string method, int status, string code, string message)
    {
        CheckWithOrigin(listener, respond, url, method, null, status, code, message);
    }

    private static void CheckWithOrigin(HttpListener listener, Action<HttpListenerContext, long> respond,
        string url, string method, string origin, int status, string code, string message, string successKey = "pairings")
    {
        Task handler = Task.Factory.StartNew(() => respond(listener.GetContext(), 0));
        var request = (HttpWebRequest)WebRequest.Create(url);
        request.Proxy = null;
        request.Method = method;
        request.Timeout = 15000;
        if (!string.IsNullOrEmpty(origin)) request.Headers["Origin"] = origin;
        if (method == "POST") request.ContentLength = 0;
        HttpWebResponse response;
        try { response = (HttpWebResponse)request.GetResponse(); }
        catch (WebException error)
        {
            response = error.Response as HttpWebResponse;
            if (response == null) throw;
        }
        using (response)
        using (var reader = new StreamReader(response.GetResponseStream(), new UTF8Encoding(false, true)))
        {
            string body = reader.ReadToEnd();
            var json = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(body);
            if ((int)response.StatusCode != status || response.ContentType != "application/json; charset=utf-8" ||
                body.Contains("private-fixture-detail") || (code == null ? !json.ContainsKey(successKey) :
                    (string)json["code"] != code || !((string)json["error"]).Contains(message)))
                throw new Exception("Unexpected HTTP response for " + status + " " + code);
        }
        handler.GetAwaiter().GetResult();
        Console.WriteLine("PASS HTTP " + status + " " + (message ?? successKey));
    }
}
