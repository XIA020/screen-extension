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
using System.Threading;
using System.Web.Script.Serialization;

internal static class ReleaseUpdateChecks
{
    private const string Token = "fixture-update-key";
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;
    private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
    private static string catalog, api, lab;
    private static int installs;
    private static int notifications;
    private static volatile bool active, cancel;
    private static ControlPanel panel;

    private static void Pass(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException("FAIL " + label);
        Console.WriteLine("PASS " + label);
    }

    private static Dictionary<string, object> Request(string url, string method, int expected = 200, string origin = null, object payload = null)
    {
        var request = (HttpWebRequest)WebRequest.Create(url);
        request.Proxy = null;
        request.Timeout = request.ReadWriteTimeout = 10000;
        request.Method = method;
        if (origin != null) request.Headers["Origin"] = origin;
        if (payload != null)
        {
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(Json.Serialize(payload));
            request.ContentType = "application/json";
            request.ContentLength = bytes.Length;
            using (var stream = request.GetRequestStream()) stream.Write(bytes, 0, bytes.Length);
        }
        else if (method == "POST") request.ContentLength = 0;
        HttpWebResponse response;
        try { response = (HttpWebResponse)request.GetResponse(); }
        catch (WebException error) { response = (HttpWebResponse)error.Response; if (response == null) throw; }
        using (response)
        {
            if ((int)response.StatusCode != expected)
                throw new InvalidOperationException("HTTP " + (int)response.StatusCode + " for " + url);
            if (expected != 200) return null;
            if (request.RequestUri.AbsolutePath == "/diagnostics")
                Pass(response.ContentType == "application/json; charset=utf-8" &&
                    response.Headers["Content-Disposition"] == "attachment; filename=TabletDisplay-diagnostics.json",
                    "diagnostic attachment includes UTF-8 JSON headers");
            using (var body = new StreamReader(response.GetResponseStream()))
                return Json.Deserialize<Dictionary<string, object>>(body.ReadToEnd());
        }
    }

    private static Dictionary<string, object> Api(string action = null, string version = "0.4.4")
    {
        return Request(api + "/update" + (action == null ? "" : "/" + action) + "?key=" + Token + "&version=" + version,
            action == null ? "GET" : "POST", origin: action == "ignore" ? api : null);
    }

    private static Dictionary<string, object> Wait(string state, string text = null)
    {
        var watch = Stopwatch.StartNew();
        Dictionary<string, object> value;
        do
        {
            value = Api();
            if (!(bool)value["busy"])
            {
                Pass((string)value["state"] == state && (text == null || ((string)value["message"]).Contains(text)),
                    "state " + state + " / " + value["message"]);
                return value;
            }
            Thread.Sleep(30);
        } while (watch.ElapsedMilliseconds < 25000);
        throw new TimeoutException("Timed out: " + Json.Serialize(value));
    }

    private static ReleaseUpdateManager Manager(string scenario, string catalogOverride = null)
    {
        var manager = new ReleaseUpdateManager(new Uri(catalogOverride ?? catalog + "/" + scenario + "/catalog"),
            lab, () => active, _ => {
                if (cancel) throw new Win32Exception(1223);
                Interlocked.Increment(ref installs);
                return null;
            }, _ => Interlocked.Increment(ref notifications));
        typeof(ControlPanel).GetField("releaseUpdate", Private).SetValue(panel, manager);
        return manager;
    }

    private static int Hits(string scenario, string route)
    {
        object value;
        return Request(catalog + "/stats", "GET").TryGetValue("/" + scenario + "/" + route, out value) ? (int)value : 0;
    }

    private static int Staging()
    {
        return Directory.GetDirectories(lab, "TabletDisplay-Update-*").Length;
    }

    private static void CheckRelease()
    {
        Pass(ReleaseUpdateManager.SupportsUpdates("x64", 19041) &&
            ReleaseUpdateManager.SupportsUpdates("x64", 19045) &&
            !ReleaseUpdateManager.SupportsUpdates("x64", 19040) &&
            !ReleaseUpdateManager.SupportsUpdates("ARM64", 26100) &&
            !ReleaseUpdateManager.SupportsUpdates("x86", 26100),
            "release updates support native x64 Win10 2004 and later");
        using (var updater = Manager("slow"))
        {
            updater.BeginCheck(false);
            var watch = Stopwatch.StartNew();
            var pending = Api();
            Pass((string)pending["state"] == "checking" && watch.ElapsedMilliseconds < 1000,
                "startup dispatch and status responsive during intentionally slow catalog");
            var offer = Wait("available");
            Pass((string)offer["currentVersion"] == AppVersion.Number && (string)offer["newVersion"] == "0.4.4" &&
                (string)offer["windowsAsset"] == "TabletDisplay-Setup-win-x64.exe" &&
                (string)offer["androidVersion"] == "12.11" && ((string)offer["androidHint"]).Contains("同签名") &&
                ((string)offer["publishedAt"]).StartsWith("2026-11-28") &&
                ((string)offer["notes"]).StartsWith("Update notes") &&
                !((string)offer["notes"]).Contains("example") && !((string)offer["notes"]).Contains("<b>"),
                "stable selection, safe notes, publication date and Android guidance");
            Request(api + "/update", "GET", 403);
            foreach (string action in new[] { "check", "check-beta", "defer", "ignore", "apply" })
            {
                Request(api + "/update/" + action, "POST", 403);
                Request(api + "/update/" + action + "?key=" + Token, "POST", 403, "http://invalid.example");
            }
            // HttpListener rejects an IP Host mismatch before the request reaches the application.
            using (var client = new TcpClient("127.0.0.1", new Uri(api).Port))
            using (var stream = client.GetStream())
            {
                stream.ReadTimeout = 2000;
                byte[] raw = System.Text.Encoding.ASCII.GetBytes("GET /update?key=" + Token +
                    " HTTP/1.1\r\nHost: localhost:" + new Uri(api).Port + "\r\nConnection: close\r\n\r\n");
                stream.Write(raw, 0, raw.Length);
                using (var reader = new StreamReader(stream))
                    Pass(!reader.ReadLine().Contains(" 200 "), "mismatched HTTP Host refused");
            }
            Console.WriteLine("PASS all update action routes enforce key and Origin");
            Api("apply", "9.0.0");
            Pass(Hits("slow", "sums") + Hits("slow", "package") + Hits("slow", "android") == 0 &&
                Staging() == 0 && installs == 0, "no asset traffic before confirmed matching-version click");

            var deferred = Api("defer");
            Pass(!(bool)deferred["remind"] && !(bool)Api()["remind"] && Hits("slow", "sums") == 0,
                "later suppresses the reminder for this session/version without downloading");
            Api("check");
            Pass((bool)Wait("available")["remind"] && (bool)Api()["canApply"] && Hits("slow", "package") == 0,
                "manual check restores the reminder and update action");
        }
    }

    private static void CheckPrimary()
    {
        cancel = false;
        using (var updater = Manager("primary-latest"))
        {
            int before = installs;
            Api("check");
            var offer = Wait("available");
            Pass((string)offer["source"] == "primary" && (string)offer["offerChannel"] == "stable" &&
                (string)offer["androidVersion"] == "12.13" && (string)offer["notes"] == "Primary release notes" &&
                Hits("primary-latest", "latest.json") == 1 && Hits("primary-latest", "catalog") == 0,
                "primary-latest offers the stable manifest without requesting GitHub");
            Api("apply");
            Pass(!(bool)Wait("complete")["remind"] && installs == before + 1 && Staging() == 0 &&
                Hits("primary-latest", "v0.4.4/SHA256SUMS.txt") == 1 &&
                Hits("primary-latest", "v0.4.4/TabletDisplay-Setup-win-x64.exe") == 1,
                "primary-latest validates the SHA-256 list, PE and signature before launching the setup stub");
        }

        foreach (string scenario in new[] { "primary-fallback", "primary-fallback-json", "primary-invalid", "primary-invalid-version", "primary-invalid-hash" })
        using (var updater = Manager(scenario))
        {
            Api("check");
            var offer = Wait("available");
            Pass((string)offer["source"] == "github" && (string)offer["androidVersion"] == "12.11" &&
                Hits(scenario, "latest.json") == 1 && Hits(scenario, "catalog") == 1,
                scenario + " discards the primary response and falls back to GitHub");
        }

        using (var updater = Manager("primary-hash-mismatch"))
        {
            int before = installs;
            Api("check");
            Wait("available");
            Api("apply");
            Wait("error", "SHA-256 不一致");
            Pass(installs == before && Staging() == 0 &&
                Hits("primary-hash-mismatch", "v0.4.4/TabletDisplay-Setup-win-x64.exe") == 0,
                "primary manifest hash mismatch stops before package download");
        }
    }

    private static void CheckIgnore()
    {
        string route = api + "/update/ignore";
        string authorized = route + "?key=" + Token + "&version=0.4.4";
        string ignoredPath = Path.Combine(lab, "ignored-update.txt");
        using (var updater = Manager("primary-latest"))
        {
            int before = notifications;
            updater.BeginCheck(false);
            Wait("available");
            Pass(SpinWait.SpinUntil(() => notifications == before + 1, 1000), "startup notifies once for an eligible offer");
            updater.BeginCheck(false);
            Wait("available");
            Request(route, "POST", 403, api);
            Request(authorized, "POST", 403);
            Request(authorized, "POST", 403, "http://invalid.example");
            Request(authorized, "GET", 404, api);
            Pass(notifications == before + 1 && (bool)Api()["remind"] && !File.Exists(ignoredPath),
                "duplicate startup notification and invalid ignore requests leave the offer intact");
            var ignored = Api("ignore");
            Pass((bool)ignored["ignored"] && !(bool)ignored["remind"] && File.ReadAllText(ignoredPath) == "0.4.4",
                "authorized ignore POST persists the offered version");
        }
        using (var updater = Manager("primary-latest"))
        {
            int before = notifications;
            updater.BeginCheck(false);
            var ignored = Wait("available");
            Pass((bool)ignored["ignored"] && !(bool)ignored["remind"] && notifications == before,
                "restart respects the ignored version and suppresses startup notification");
            Api("check");
            var offer = Wait("available");
            Pass((bool)offer["remind"] && !(bool)offer["ignored"] && !File.Exists(ignoredPath) && notifications == before,
                "manual check clears the ignored version and restores the in-app reminder");
        }
    }

    private static void CheckBeta()
    {
        Version parsed;
        int revision;
        Pass(ReleaseUpdateManager.TryBetaVersion("v0.4.3-beta.1", out parsed, out revision) &&
             parsed == new Version(0, 4, 3) && revision == 1 &&
             !ReleaseUpdateManager.TryStableVersion("v0.4.3-beta.1", out parsed),
             "beta.1 parses only through the explicit beta parser");
        using (var updater = Manager("beta-current"))
        {
            updater.BeginCheck(false);
            Wait("available");
            Pass(Hits("beta-current", "beta.json") == 0, "startup requests only the stable catalog");
            Api("check-beta");
            Wait("current", "该渠道最新版");
            Pass(Hits("beta-current", "beta.json") == 1, "manual beta route does not offer a same-base beta to stable");
        }
        using (var updater = Manager("beta-next"))
        {
            Api("check-beta");
            var beta = Wait("available");
            Pass((string)beta["newVersion"] == "0.4.4-beta.1" && (string)beta["currentChannel"] == "stable" &&
                (string)beta["windowsAsset"] == "TabletDisplay-Setup.exe", "manual beta route offers a newer beta");
            Api("check");
            Pass((string)Wait("available")["newVersion"] == "0.4.4", "manual stable check returns to the stable catalog");
        }
    }

    private static void CheckUnavailable()
    {
        foreach (string scenario in new[] { "current", "only-test", "empty", "wrong-arch", "503", "404" })
        using (var updater = Manager(scenario))
        {
            Api("check");
            if (scenario == "current") Wait("current", "当前已是最新版");
            else if (scenario == "503" || scenario == "404") Wait("unavailable", "HTTP " + scenario);
            else Wait("no-release", scenario == "wrong-arch" ? "Windows x64" : "暂无已发布的正式版");
            Pass(Hits(scenario, "package") == 0, scenario + " produces no installer download");
        }
        using (var updater = Manager("timeout"))
        {
            var watch = Stopwatch.StartNew();
            updater.BeginCheck(false);
            Wait("offline", "连接超时");
            Pass(watch.ElapsedMilliseconds < 7500, "stalled catalog request is aborted within the startup check deadline");
        }
        using (var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
        {
            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            string unreachable = "http://127.0.0.1:" + ((IPEndPoint)socket.LocalEndPoint).Port + "/catalog";
            using (var updater = Manager("offline", unreachable))
            {
                updater.BeginCheck(false);
                Wait("offline", "离线");
            }
        }
    }

    private static void CheckFailures()
    {
        var cases = new Dictionary<string, string> {
            { "tamper", "SHA-256 校验失败" }, { "bad-signature", "签名无效" }, { "missing-list", "缺少 SHA256SUMS.txt" },
            { "missing-line", "缺少该安装包" }, { "bad-redirect", "拒绝不受信任的下载重定向" },
            { "wrong-source", "下载地址不受信任" }, { "wrong-version", "版本与正式发布版本不一致" }
        };
        foreach (var scenario in cases)
        using (var updater = Manager(scenario.Key))
        {
            Api("check");
            var offer = Wait("available");
            Api("apply", (string)offer["newVersion"]);
            Wait("error", scenario.Value);
            Pass(Staging() == 0 && installs == 0, scenario.Key + " leaves no temporary files or installer launch");
        }
    }

    private static void CheckWaiting()
    {
        using (var updater = Manager("redirect"))
        {
            active = true;
            Api("check");
            Wait("available");
            Api("apply");
            Wait("waiting-stream", "等待串流结束");
            Pass(Staging() == 1 && installs == 0 && Hits("redirect", "download") == 1 &&
                Hits("redirect", "sums") == 1, "verified download and same-origin redirect while active; no installer launch");
            active = false;
            Api("apply");
            Wait("complete");
            Pass(Staging() == 0 && installs == 1 && Hits("redirect", "download") == 1,
                "idle continuation reuses verified download and launches exactly once");
        }
        using (var updater = Manager("cancel"))
        {
            cancel = true;
            Api("check");
            Wait("available");
            Api("apply");
            Wait("error", "已取消安装");
            Pass(Staging() == 0 && installs == 1 && (bool)Api()["canApply"], "cancel clears staged files and allows retry");
        }
    }

    private static void CheckDiagnosticRoutes()
    {
        string diagnostic = api + "/diagnostics/";
        string auth = "?key=" + Token;
        foreach (string route in new[] { "upload-preview", "upload" })
        {
            Request(diagnostic + route, "POST", 403, api);
            Request(diagnostic + route + auth, "POST", 403, "http://invalid.example");
            Request(diagnostic + route + auth, "POST", 403);
        }
        Pass(true, "diagnostic POST routes require both local key and same Origin");
        Request(diagnostic + "upload" + auth, "POST", 415, api);
        Request(diagnostic + "upload" + auth, "POST", 409, api, new { ticket = "unissued" });
        foreach (string note in new[] { "离线测试", "限流", "禁用" })
        {
            var preview = Request(diagnostic + "upload-preview" + auth, "POST", 200, api, new { note, contact = "测试 QQ" });
            var body = (Dictionary<string, object>)preview["preview"];
            string exact = (string)body["Json"];
            int length = System.Text.Encoding.UTF8.GetByteCount(exact);
            var envelope = Json.Deserialize<Dictionary<string, object>>(exact);
            var payload = (Dictionary<string, object>)envelope["payload"];
            Pass((bool)body["IsValid"] && (int)body["Utf8ByteCount"] == length && length < 32768 &&
                (int)envelope["schemaVersion"] == 1 && (string)envelope["app"] == "screen-extension" &&
                (string)envelope["version"] == "0.4.3" && (string)envelope["channel"] == "stable" &&
                (string)envelope["note"] == note && (string)envelope["contact"] == "测试 QQ" &&
                payload.ContainsKey("virtualDriver") && payload.ContainsKey("windows") && payload.ContainsKey("audio") &&
                !exact.Contains(Token), "complete stable diagnostic preview and UTF-8 size: " + note);
            var stats = Request(catalog + "/stats", "GET");
            object count;
            int before = stats.TryGetValue("diagnostic-uploads", out count) ? (int)count : 0;
            var ticket = new { ticket = (string)preview["ticket"] };
            var result = Request(diagnostic + "upload" + auth, "POST", 200, api, ticket);
            if (note == "离线测试")
                Pass((bool)result["Success"] && (string)result["Code"] == "SE-7K4M9Q", "loopback upload gives a feedback code");
            else if (note == "限流")
                Pass((string)result["ErrorCode"] == "rate_limited" && (int)result["RetryAfterSeconds"] == 17, "rate limit includes retry time");
            else
                Pass((string)result["ErrorCode"] == "disabled", "disabled response is preserved");
            Request(diagnostic + "upload" + auth, "POST", 409, api, ticket);
            stats = Request(catalog + "/stats", "GET");
            Pass((string)stats["diagnostic-body"] == exact && (int)stats["diagnostic-uploads"] == before + 1,
                "confirmed preview is sent byte-for-byte only once: " + note);
        }
    }

    internal static bool IsOrphanFixture { get { return true; } }
    private static int cleanupRequests;
    internal static int RemoveFixtureOrphans()
    {
        return Interlocked.Increment(ref cleanupRequests) == 1 ? 1 : -1;
    }

    private static void CheckOrphanedTargets()
    {
        var main = new TabletDisplay.DisplayPaths.DesktopSource { Name = "DISPLAY1", Width = 1920, Height = 1080 };
        var external = new TabletDisplay.DisplayPaths.DesktopSource { Name = "DISPLAY2", X = -1920, Width = 1920, Height = 1080 };
        var orphan = new TabletDisplay.DisplayPaths.DesktopSource { Name = "DISPLAY31", X = 1920, Width = 1920, Height = 1080 };
        var parsec = new TabletDisplay.DisplayPaths.DesktopSource { Name = "DISPLAY32", X = 3840, Width = 1920, Height = 1080 };
        var primary = new TabletDisplay.DisplayPaths.DesktopTarget { Key = "a:1", SourceName = main.Name, PrimarySource = true, DevicePath = "physical" };
        var physical = new TabletDisplay.DisplayPaths.DesktopTarget { Key = "a:31", SourceName = external.Name };
        var mtt = new TabletDisplay.DisplayPaths.DesktopTarget { Key = "b:31", SourceName = orphan.Name, Mtt = true };
        var other = new TabletDisplay.DisplayPaths.DesktopTarget { Key = "c:31", SourceName = parsec.Name, OtherVirtual = true };
        var clone = new TabletDisplay.DisplayPaths.DesktopTarget { Key = "b:32", SourceName = main.Name,
            Mtt = true, PrimarySource = true, CloneGroup = "primary" };
        primary.CloneGroup = clone.CloneGroup;
        var layout = new TabletDisplay.DisplayPaths.DesktopLayout(new[] { main, external, orphan, parsec },
            new[] { primary, physical, mtt, other, clone }, "fixture");
        Pass(TabletDisplay.DisplayPaths.FindOrphanedTargets(layout, false, null).SequenceEqual(new[] { mtt, other }),
            "unbound desktop discovers active MttVDD DISPLAY31 and Parsec without any cached target");
        var selected = TabletDisplay.DisplayPaths.RemovableOrphanedTargets(layout, false, null);
        var remaining = TabletDisplay.DisplayPaths.WithoutTarget(layout.Targets, candidate => candidate.Key, selected[0].Key);
        Pass(selected.SequenceEqual(new[] { mtt, other }) && remaining.Contains(physical) &&
            remaining.Contains(primary) && remaining.Contains(clone), "exact target detachment preserves physical and same-source primary clone paths");
        Pass(TabletDisplay.DisplayPaths.RemovableOrphanedTargets(layout, false, mtt.Key).SequenceEqual(new[] { other }),
            "explicitly retained target is excluded from orphan cleanup");
        Pass(TabletDisplay.DisplayPaths.RemovableOrphanedTargets(layout, true, null).Length == 0,
            "active streaming protects both slots and unbound targets");
        var cloneOnly = new TabletDisplay.DisplayPaths.DesktopLayout(new[] { main, orphan }, new[] { clone, mtt }, "unsafe");
        Pass(TabletDisplay.DisplayPaths.RemovableOrphanedTargets(cloneOnly, false, null).Length == 0,
            "virtual primary without confirmed retained physical origin prevents all orphan removal");
        mtt.CloneGroup = "external";
        physical.CloneGroup = "external";
        Pass(TabletDisplay.DisplayPaths.RemovableOrphanedTargets(layout, false, null).SequenceEqual(new[] { other }),
            "non-primary clone paths are visible but protected from orphan cleanup");
        string report = Json.Serialize(DiagnosticReport.DescribeOrphanedDisplays(layout, false, null, false));
        Pass(report == "{\"count\":2,\"cleanupEligible\":1,\"state\":\"idle\"}" &&
            !report.Contains("DISPLAY31") && !report.Contains(mtt.Key), "orphan diagnostics expose aggregate counts without source names or keys");
        report = Json.Serialize(DiagnosticReport.DescribeOrphanedDisplays(layout, true, null, false));
        Pass(report.Contains("stream-protected") && report.Contains("\"cleanupEligible\":0"),
            "diagnostics record stream protection");
    }

    private static void CheckActiveSlotProtection(Array sessions)
    {
        var protectedMethod = typeof(ControlPanel).GetMethod("OrphanCleanupProtected", Private);
        var sessionType = sessions.GetType().GetElementType();
        var main = Activator.CreateInstance(sessionType, true);
        var second = Activator.CreateInstance(sessionType, true);
        sessionType.GetField("Remote").SetValue(main, true);
        sessionType.GetField("Remote").SetValue(second, true);
        try
        {
            sessions.SetValue(main, 0);
            Pass((bool)protectedMethod.Invoke(panel, new object[] { false }), "primary control session blocks orphan cleanup");
            sessions.SetValue(second, 1);
            Pass((bool)protectedMethod.Invoke(panel, new object[] { false }), "dual control sessions block orphan cleanup");
            sessions.SetValue(null, 0);
            Pass((bool)protectedMethod.Invoke(panel, new object[] { false }), "secondary control session alone blocks orphan cleanup");
        }
        finally
        {
            sessions.SetValue(null, 0);
            sessions.SetValue(null, 1);
        }
    }

    private static void CheckOrphanCleanupRoute()
    {
        string route = api + "/displays/orphans/cleanup";
        Request(route, "POST", 403, api);
        Request(route + "?key=" + Token, "POST", 403);
        Request(route + "?key=" + Token, "POST", 403, "http://invalid.example");
        Request(route + "?key=" + Token, "GET", 404, api);
        Pass(cleanupRequests == 0, "orphan cleanup rejects missing key, missing Origin, foreign Origin and GET");
        var result = Request(route + "?key=" + Token, "POST", 200, api);
        Pass((int)result["removed"] == 1 && !(bool)result["deferred"], "authenticated cleanup POST reports removed targets");
        result = Request(route + "?key=" + Token, "POST", 200, api);
        Pass((int)result["removed"] == 0 && (bool)result["deferred"], "authenticated cleanup POST reports protected topology");
    }

    private static int Main(string[] args)
    {
        try
        {
            CheckOrphanedTargets();
            lab = args[0];
            catalog = "http://127.0.0.1:" + args[1];
            api = "http://127.0.0.1:" + args[2];
            using (var server = new HttpListener())
            {
                server.Prefixes.Add(api + "/");
                server.Start();
                panel = (ControlPanel)FormatterServices.GetUninitializedObject(typeof(ControlPanel));
                typeof(ControlPanel).GetField("server", Private).SetValue(panel, server);
                typeof(ControlPanel).GetField("token", Private).SetValue(panel, Token);
                typeof(ControlPanel).GetField("diagnosticUploadGate", Private).SetValue(panel, new object());
                typeof(ControlPanel).GetField("diagnosticUploader", Private).SetValue(panel,
                    DiagnosticUploader.CreateForLoopbackTests(catalog + "/api/diagnostics/upload"));
                typeof(ControlPanel).GetField("audioFollowLock", Private).SetValue(panel, new object());
                typeof(ControlPanel).GetField("audioFollow", Private).SetValue(panel, new AudioFollowDisplay(
                    Path.Combine(lab, "diagnostic-audio.json"), null, null, () => null));
                var recoveries = typeof(ControlPanel).GetField("recoveries", Private);
                var recoveryType = recoveries.FieldType.GetElementType();
                var recoverySlots = Array.CreateInstance(recoveryType, 2);
                for (int slot = 0; slot < 2; slot++)
                    recoverySlots.SetValue(Activator.CreateInstance(recoveryType, true), slot);
                recoveries.SetValue(panel, recoverySlots);
                var owner = (CameraPreview)FormatterServices.GetUninitializedObject(typeof(CameraPreview));
                typeof(CameraPreview).GetField("controlLock", Private).SetValue(owner, new object());
                var sessionField = typeof(CameraPreview).GetField("sessions", Private);
                var sessions = Array.CreateInstance(sessionField.FieldType.GetElementType(), 2);
                sessionField.SetValue(owner, sessions);
                typeof(CameraPreview).GetField("primaryAddress", Private).SetValue(owner, IPAddress.Loopback);
                typeof(CameraPreview).GetProperty("CameraAddon", Private).SetValue(owner, new CameraAddonManager(lab), null);
                typeof(ControlPanel).GetField("owner", Private).SetValue(panel, owner);
                typeof(ControlPanel).GetField("nearby", Private).SetValue(panel, new NearbyDevices());
                CheckActiveSlotProtection(sessions);
                var thread = new Thread(() => typeof(ControlPanel).GetMethod("Listen", Private).Invoke(panel, null)) { IsBackground = true };
                thread.Start();
                try
                {
                    var state = Request(api + "/state?key=" + Token, "GET");
                    Console.WriteLine("STATE_VERSION " + (string)state["version"]);
                    Request(api + "/diagnostics", "GET", 403);
                    Request(api + "/diagnostics?key=" + Token, "GET", 403, "http://invalid.example");
                    var diagnostic = Request(api + "/diagnostics?key=" + Token, "GET");
                    Pass(diagnostic.ContainsKey("logs") && diagnostic.ContainsKey("ports") &&
                        !Json.Serialize(diagnostic).Contains(Token), "diagnostic route is authenticated and does not export the access key");
                    CheckOrphanCleanupRoute();
                    CheckDiagnosticRoutes();
                    CheckRelease(); CheckUnavailable(); CheckFailures(); CheckWaiting(); CheckBeta();
                    CheckPrimary(); CheckIgnore();
                }
                finally { server.Close(); thread.Join(3000); }
            }
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
}
