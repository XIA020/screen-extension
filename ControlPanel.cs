using System;
using System.Collections.Generic;
using System.Drawing;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using System.Xml;
using TabletDisplay;

internal sealed class ControlPanel : IDisposable
{
    private readonly HttpListener server = new HttpListener();
    private static readonly ConditionalWeakTable<HttpListenerResponse, object> startedResponses =
        new ConditionalWeakTable<HttpListenerResponse, object>();
    private readonly CameraPreview owner;
#if PANEL_HTTP_CHECKS
    internal Func<Guid, int> ConnectFixture { private get; set; }
    internal Func<Tuple<int, string, string>> PairingFixture { private get; set; }
    internal static Action<ProcessStartInfo> DisplayProcessFixture { private get; set; }
    internal Func<string, Func<bool>, Func<DisplayPaths.DesktopLayout, DisplayPaths.DesktopTarget[], Action>, string, int> RemoveOrphanedTargetsFixture { private get; set; }
    internal Action<string, int> ExitScriptFixture { private get; set; }
    internal Func<int, bool> SlotOccupiedFixture { private get; set; }
    internal Func<int, CameraPreview.DeviceState> DeviceStateFixture { private get; set; }
    internal Func<int, string, object, bool> DisconnectFixture { private get; set; }
    internal Func<string> RetainedTargetFixture { private get; set; }
    internal Func<bool> HasSecondaryRuntimeFixture { private get; set; }
    internal Func<string> SecondaryAudioEndpointFixture { private get; set; }
    internal Func<bool> HasPrimaryIdentityFixture { private get; set; }
    internal Func<bool, bool> MttAdapterTaskFixture { private get; set; }
    internal static Action<string> RequestLogFixture { private get; set; }
#endif
    private readonly NearbyDevices nearby = new NearbyDevices();
    private readonly string token = LoadPanelKey();
    private readonly object panelPageLock = new object();
    private readonly Stopwatch panelAge = Stopwatch.StartNew();
    private string panelPage, panelNavigation;
    private long panelPageUntil, panelLaunchUntil;
    private double httpReadyMilliseconds;
    private bool panelOpenQueued;
    private readonly string panelHeartbeatPath = PanelSessionPath("panel-heartbeat-");
    private long nextPanelHeartbeat;
    private volatile string reconnectStage;
    private readonly NotifyIcon tray;
    private readonly Icon trayIcon;
    private string existingSunshineAuthorization;
    private readonly System.Threading.Timer lease;
    private readonly System.Threading.Timer displayTimer;
    private readonly object displayLifecycle = new object();
    private readonly IdleDisplayRetry[] idleDisplayRetries = { new IdleDisplayRetry(), new IdleDisplayRetry() };
    private bool idleCleanupQueued, idleCleanupActive;
    private readonly IdleDisplayRetry orphanCleanupRetry = new IdleDisplayRetry();
    private long displayPreparationUntil;
    private string orphanCleanupRevision;
    private readonly object audioFollowLock = new object();
    private readonly string[] captureBackends = new string[2];
    private readonly int[] observedCaptureRebuilds = new int[2];
    private readonly DateTime[] captureChecked = new DateTime[2];
    private readonly Rectangle[] lastCapture = new Rectangle[2];
    private readonly object captureLock = new object();
    private readonly CaptureRecovery[] recoveries = { new CaptureRecovery(), new CaptureRecovery() };
    private readonly string primaryLog;
    private readonly string primaryConfigPath;
    private readonly int primaryBasePort = 47989;
    private readonly int secondaryBasePort = 49989;
    private readonly string hostIsolation = "legacy";
    private volatile string primaryTarget;
    private readonly bool mttTasksUnbound;
    private long lastPage;
    private readonly AudioFollowDisplay audioFollow = new AudioFollowDisplay();
    private readonly ILiveAudioHostClient liveAudioClient = new LiveAudioHostClient();
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, object> knownLiveSessions =
        new System.Runtime.CompilerServices.ConditionalWeakTable<object, object>();
    private readonly LiveSlotAudioState[] liveSlotStates = new LiveSlotAudioState[2];
    private readonly object connectLifecycle = new object();
    private readonly Dictionary<string, bool> pendingAudioRestore = new Dictionary<string, bool>();
    private volatile bool audioTransition;
    private readonly Dictionary<string, int> ordinaryRecoverySlots = new Dictionary<string, int>();
    private volatile bool closing;
    private TopologyRecovery topologyRecovery;
    private volatile string lastActivePrimaryTarget, lastActiveSecondaryTarget;
    private readonly TargetRecovery[] driverRecovery = { new TargetRecovery(), new TargetRecovery() };
    private volatile string recoveredTopology;
    private volatile bool topologySuspended;
    private readonly string identityCancelName = @"Local\TabletDisplay-IdentityCancel-" + Guid.NewGuid().ToString("N");
    private readonly EventWaitHandle identityCancellation;
    private string panelAuthority;
    private string Origin { get { return panelAuthority == null ? "http://127.0.0.1:47998" : "http://" + panelAuthority; } }

    internal static int ConfiguredCompanionPort(string directory)
    {
        try
        {
            string path = Path.Combine(directory, "managed.json");
            if (File.Exists(path))
            {
                var settings = new JavaScriptSerializer().Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
                string value;
                int port;
                if (settings.TryGetValue("primaryPort", out value) && int.TryParse(value, out port) &&
                    (port == 48989 || port == 50989 || port == 52989)) return port + 7;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        return 47996;
    }
    private static readonly string SecondaryRuntimeDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TabletDisplay", "second-display");
    private static readonly string AudioCaptureData = Path.Combine(SecondaryRuntimeDirectory, "audio-capture");
    private static readonly string DeviceNamesPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TabletDisplay", "device-names.json");
    private static readonly string PrimaryTargetPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TabletDisplay", "primary-target");

    private readonly AudioRefreshScheduler audioWindowRefresh;
    private readonly WindowEventCallback windowEvent;
    private readonly IntPtr moveHook, locationHook;
    private delegate void WindowEventCallback(IntPtr hook, uint kind, IntPtr window, int objectId,
        int childId, uint thread, uint time);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint first, uint last, IntPtr module, WindowEventCallback callback,
        uint process, uint thread, uint flags);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hook);

    private readonly ReleaseUpdateManager releaseUpdate;

    private readonly DiagnosticUploader diagnosticUploader;
    private readonly object diagnosticUploadGate = new object();
    private DiagnosticUploadRequest pendingDiagnosticUpload;
    private string diagnosticUploadTicket;
    private DateTime diagnosticUploadExpires;

    public ControlPanel(CameraPreview owner, DiagnosticUploader uploader = null)
    {
        this.owner = owner;
        diagnosticUploader = uploader ?? new DiagnosticUploader();
        identityCancellation = new EventWaitHandle(false, EventResetMode.ManualReset, identityCancelName);
        if (IsManagedDisplay())
        {
            var profile = new JavaScriptSerializer().Deserialize<Dictionary<string, string>>(File.ReadAllText(
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "managed.json")));
            string setting;
            int port;
            if (profile.TryGetValue("secondaryPort", out setting) && int.TryParse(setting, out port) &&
                (port == 49089 || port == 51089 || port == 53089)) secondaryBasePort = port;
            if (profile.TryGetValue("isolationMode", out setting) && (setting == "coexist" || setting == "dedicated"))
                hostIsolation = setting;
            string savedPrimaryTarget;
            if (profile.TryGetValue("primaryTarget", out savedPrimaryTarget))
                primaryTarget = savedPrimaryTarget;
            else if (File.Exists(PrimaryTargetPath)) primaryTarget = File.ReadAllText(PrimaryTargetPath);
            mttTasksUnbound = profile.TryGetValue("mttTasksReady", out setting) && setting == "0";
            string config;
            if (profile.TryGetValue("sunshineConfig", out config))
            {
                primaryConfigPath = config;
                primaryLog = Path.Combine(Path.GetDirectoryName(config), "sunshine.log");
            }
            string explicitLog;
            if (profile.TryGetValue("sunshineLog", out explicitLog) && !string.IsNullOrWhiteSpace(explicitLog))
                primaryLog = explicitLog;
        }
        else
        {
            primaryConfigPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, @"live-audio-host\config\sunshine.conf");
            primaryLog = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, @"live-audio-host\config\sunshine.log");
            string existingProfilePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "existing-sunshine.json");
            if (File.Exists(existingProfilePath))
            {
                try
                {
                    var existingProfile = new JavaScriptSerializer().Deserialize<Dictionary<string, string>>(
                        File.ReadAllText(existingProfilePath));
                    string cfg, explicitLog;
                    if (existingProfile != null && existingProfile.TryGetValue("sunshineConfig", out cfg) &&
                        !string.IsNullOrWhiteSpace(cfg))
                    {
                        primaryConfigPath = cfg;
                        primaryLog = Path.Combine(Path.GetDirectoryName(cfg), "sunshine.log");
                    }
                    if (existingProfile != null && existingProfile.TryGetValue("sunshineLog", out explicitLog) &&
                        !string.IsNullOrWhiteSpace(explicitLog))
                    {
                        primaryLog = explicitLog;
                    }
                }
                catch (IOException) { }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
            }
        }
        primaryBasePort = ReadConfiguredBasePort(primaryConfigPath, 47989);
        nearby.SetStreamingPorts(primaryBasePort, secondaryBasePort);
        releaseUpdate = new ReleaseUpdateManager(HasStreamForUpdate, NotifyRelease);
        if (owner.CompanionPort > 0 && owner.CompanionPort != 47996)
            panelAuthority = "127.0.0.1:" + (owner.CompanionPort + 2).ToString(CultureInfo.InvariantCulture);
        server.Prefixes.Add(Origin + "/");
        server.Start();
        using (var process = Process.GetCurrentProcess())
            httpReadyMilliseconds = Math.Max(0, (DateTime.UtcNow - process.StartTime.ToUniversalTime()).TotalMilliseconds);
        var menu = new ContextMenuStrip();
        menu.Items.Add("打开控制面板", null, (sender, args) => Open());
        menu.Items.Add("配对管理", null, (sender, args) => Open("#paired-devices"));
        menu.Items.Add("退出控制面板", null, (sender, args) => owner.Dispose());
        trayIcon = Icon.ExtractAssociatedIcon(typeof(ControlPanel).Assembly.Location);
        tray = new NotifyIcon {
            Icon = trayIcon ?? SystemIcons.Application, Text = "屏幕扩展控制台", Visible = true, ContextMenuStrip = menu
        };
        tray.DoubleClick += (sender, args) => Open();
        tray.BalloonTipClicked += (sender, args) => Open();
        lease = new System.Threading.Timer(_ => {
            if (closing || !owner.CameraEnabled) return;
            if (Stopwatch.GetTimestamp() - Interlocked.Read(ref lastPage) > Stopwatch.Frequency * 6)
                owner.StopCameras();
        }, null, Timeout.Infinite, Timeout.Infinite);
        audioWindowRefresh = new AudioRefreshScheduler(() => UpdateAudioFollow());
        windowEvent = (hook, kind, window, objectId, childId, thread, timestamp) => {
            if (!closing && window != IntPtr.Zero && objectId == 0 && childId == 0)
                audioWindowRefresh.Schedule(AudioWindowDelay(kind));
        };
        topologyRecovery = new TopologyRecovery(1200, RefreshAfterTopology);
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        displayTimer = new System.Threading.Timer(_ => {
            audioWindowRefresh.Schedule(0);
            CheckIdleDisplays(null);
        }, null, 1000, 1000);
        moveHook = SetWinEventHook(0x000b, 0x000b, IntPtr.Zero, windowEvent, 0, 0, 2);
        locationHook = SetWinEventHook(0x800b, 0x800b, IntPtr.Zero, windowEvent, 0, 0, 2);
        new Thread(Listen) { IsBackground = true }.Start();
        releaseUpdate.BeginCheck(false);
        string captureData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            @"TabletDisplay\second-display\audio-capture");
        if (HasPrimaryIdentityRecovery(captureData))
            ThreadPool.QueueUserWorkItem(_ => MaintainCaptureIdentity("-RecoverPrimaryIdentity"));
    }

    private void NotifyRelease(string version)
    {
        if (closing || tray == null) return;
        try
        {
            tray.ShowBalloonTip(8000, "屏幕扩展有新版本",
                "发现新版本 v" + version + "，点击打开控制台更新。", ToolTipIcon.Info);
        }
        catch (Exception) { }
    }

    private static bool HasPrimaryIdentityRecovery(string directory)
    {
        try
        {
            return Directory.EnumerateDirectories(directory, "primary-identity*").Any(path =>
            {
                string name = Path.GetFileName(path);
                Guid token;
                return name == "primary-identity" || (name.StartsWith("primary-identity-", StringComparison.Ordinal) &&
                    Guid.TryParseExact(name.Substring("primary-identity-".Length), "N", out token));
            });
        }
        catch (DirectoryNotFoundException) { return false; }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }

    private static string PanelSessionPath(string prefix)
    {
        using (var process = Process.GetCurrentProcess())
            return Path.Combine(Path.GetDirectoryName(PrimaryTargetPath), prefix + process.SessionId);
    }

    private static string LoadPanelKey()
    {
        string path = PanelSessionPath("panel-key-");
        string directory = Path.GetDirectoryName(path);
        byte[] scope = Encoding.ASCII.GetBytes("TabletDisplay browser console");
        try
        {
            if (File.Exists(path))
            {
                var saved = ProtectedData.Unprotect(File.ReadAllBytes(path), scope, DataProtectionScope.CurrentUser);
                if (saved.Length == 16) return new Guid(saved).ToString("N");
            }
        }
        catch (CryptographicException) { }
        catch (IOException) { }
        var key = Guid.NewGuid();
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(path, ProtectedData.Protect(key.ToByteArray(), scope, DataProtectionScope.CurrentUser));
        return key.ToString("N");
    }

    private bool HasRecentPanelHeartbeat()
    {
        if (panelHeartbeatPath == null) return false;
        try
        {
            var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(panelHeartbeatPath);
            return age >= TimeSpan.Zero && age < TimeSpan.FromSeconds(5);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private void RecordPanelHeartbeat()
    {
        if (panelAge.ElapsedMilliseconds < nextPanelHeartbeat) return;
        nextPanelHeartbeat = panelAge.ElapsedMilliseconds + 2000;
        try { File.WriteAllText(panelHeartbeatPath, ""); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal void Open(string fragment = "")
    {
        lock (panelPageLock)
        {
            if (fragment == "#devices" || fragment == "#paired-devices")
            {
                panelNavigation = fragment;
                Monitor.PulseAll(panelPageLock);
            }
            long now = panelAge.ElapsedMilliseconds;
            if (panelPageUntil > now || panelLaunchUntil > now || panelOpenQueued) return;
            panelOpenQueued = true;
        }
        ThreadPool.QueueUserWorkItem(_ => {
            if (panelAge.ElapsedMilliseconds < 1200 && HasRecentPanelHeartbeat())
            {
                lock (panelPageLock)
                {
                    while (!closing && panelPage == null)
                    {
                        int remaining = (int)Math.Max(0, 1200 - panelAge.ElapsedMilliseconds);
                        if (remaining == 0) break;
                        Monitor.Wait(panelPageLock, remaining);
                    }
                }
            }
            string destination;
            lock (panelPageLock)
            {
                panelOpenQueued = false;
                long now = panelAge.ElapsedMilliseconds;
                if (closing || panelPageUntil > now || panelLaunchUntil > now) return;
                panelLaunchUntil = now + 12000;
                destination = PageUrl + panelNavigation;
                panelNavigation = null;
            }
            try { Process.Start(new ProcessStartInfo(destination) { UseShellExecute = true }); }
            catch (System.ComponentModel.Win32Exception)
            {
                lock (panelPageLock) panelLaunchUntil = 0;
            }
        });
    }

    private void WatchPanelPage(string page, HttpListenerResponse response)
    {
        Guid pageId;
        if (!Guid.TryParseExact(page, "D", out pageId))
        {
            ReplyError(response, 400);
            return;
        }
        lock (panelPageLock)
        {
            if (panelPageUntil > panelAge.ElapsedMilliseconds)
            {
                // A duplicate page can take over after the current page closes.
                response.SendChunked = true;
                response.ContentType = "text/event-stream";
                byte[] duplicate = Encoding.UTF8.GetBytes("retry: 2000\n: waiting\n\n");
                WriteResponse(response, duplicate);
                return;
            }
            panelPage = page;
            panelPageUntil = panelAge.ElapsedMilliseconds + 5000;
            panelLaunchUntil = 0;
            Monitor.PulseAll(panelPageLock);
        }
        response.ContentType = "text/event-stream";
        response.SendChunked = true;
        try
        {
            while (!closing)
            {
                string navigation;
                lock (panelPageLock)
                {
                    if (panelPage != page) return;
                    navigation = panelNavigation;
                    panelNavigation = null;
                    panelPageUntil = panelAge.ElapsedMilliseconds + 5000;
                }
                try
                {
                    byte[] update = Encoding.UTF8.GetBytes("retry: 400\ndata: " + (navigation ?? "") + "\n\n");
                    startedResponses.GetOrCreateValue(response);
                    response.OutputStream.Write(update, 0, update.Length);
                    response.OutputStream.Flush();
                    RecordPanelHeartbeat();
                }
                catch (Exception error)
                {
                    lock (panelPageLock) if (panelNavigation == null) panelNavigation = navigation;
                    AbortResponse(response, error);
                    return;
                }
                lock (panelPageLock)
                    if (!closing && panelPage == page && panelNavigation == null)
                        Monitor.Wait(panelPageLock, 1500);
            }
        }
        finally { ReleasePanelPage(page); }
    }

    private void ReleasePanelPage(string page)
    {
        lock (panelPageLock)
        {
            if (page == null || panelPage != page) return;
            panelPage = null;
            panelPageUntil = 0;
        }
    }

    public string PageUrl { get { return Origin + "/?key=" + token; } }

    private void Listen()
    {
        while (server.IsListening)
        {
            HttpListenerContext context;
            try { context = server.GetContext(); }
            catch (HttpListenerException) { return; }
            catch (ObjectDisposedException) { return; }

            string route = context.Request.Url.AbsolutePath;
            bool isPairingRequest = route == "/pair" || route == "/paired-devices";
            bool isPageWatch = route == "/panel-page" && context.Request.HttpMethod == "GET";
            bool isAudioStatus = route == "/audio-mode" && context.Request.HttpMethod == "GET";
            bool isCameraAddon = route == "/camera-addon" || route == "/camera-addon/install";
            bool isMicRoute = route == "/mic-addon" || route == "/mic-addon/install" || route == "/mic-addon/uninstall" || route == "/mic/session";
            bool isReleaseUpdate = route == "/update" || route.StartsWith("/update/", StringComparison.Ordinal);
            bool isDiagnostic = route == "/diagnostics" || route == "/diagnostics/upload-preview" || route == "/diagnostics/upload";
            if (isReleaseUpdate || isDiagnostic || isPairingRequest || isPageWatch || isAudioStatus || isCameraAddon || isMicRoute || context.Request.HttpMethod == "POST" &&
                (route == "/invite" || route == "/second-display" || route == "/second-display/stop" ||
                 route == "/devices/scan" || route == "/devices/connect" || route == "/audio-mode"))
            {
                    long received = Stopwatch.GetTimestamp();
                ThreadPool.QueueUserWorkItem(ignored => Respond(context, received));
                continue;
            }
            Respond(context);
        }
    }

    private sealed class AudioTiming
    {
        private readonly List<string> entries = new List<string>();

        internal void Add(string name, long start)
        {
            double ms = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
            entries.Add(name + ";dur=" + ms.ToString("F2", System.Globalization.CultureInfo.InvariantCulture));
        }

        internal string Header { get { return string.Join(", ", entries); } }
    }

    internal string[] ReadFollowReservedEndpoints()
    {
        return ReadFollow(settings => settings.ReservedRenderEndpoints());
    }

    private string CollectDiagnosticJson()
    {
        return new JavaScriptSerializer().Serialize(DiagnosticReport.Collect(primaryLog, SecondaryRuntimeDirectory,
            ReadFollow(settings => settings.FollowEndpoint != null || settings.LiveFollowEndpoint != null),
            hostIsolation, primaryBasePort, secondaryBasePort, DescribeCapture,
            () => ReadFollow(settings => new {
                mode = !settings.Enabled ? "off" : settings.IsLiveSwitch ? "live" : "legacy",
                slot = settings.Enabled ? settings.FollowSlot : 0,
                transition = audioTransition
            }), DescribeOrphanedDisplayDiagnostics,
            () => owner.MicReturn == null ? null : owner.MicReturn.DescribeDiagnostic()));
    }

    private void HandleDiagnosticUpload(HttpListenerContext context, bool preview)
    {
        var request = context.Request;
        var response = context.Response;
        var json = new JavaScriptSerializer();
        if (!string.Equals((request.ContentType ?? "").Split(';')[0].Trim(),
            "application/json", StringComparison.OrdinalIgnoreCase))
        {
            ReplyError(response, 415);
            return;
        }
        if (request.ContentLength64 < 1 || request.ContentLength64 > 8192)
        {
            ReplyError(response, request.ContentLength64 > 8192 ? 413 : 400);
            return;
        }
        Dictionary<string, string> fields;
        try
        {
            using (var reader = new StreamReader(request.InputStream, new UTF8Encoding(false, true), false))
                fields = json.Deserialize<Dictionary<string, string>>(reader.ReadToEnd());
        }
        catch (ArgumentException) { ReplyError(response, 400); return; }
        catch (InvalidOperationException) { ReplyError(response, 400); return; }
        if (fields == null) { ReplyError(response, 400); return; }

        if (preview)
        {
            string note, contact;
            fields.TryGetValue("note", out note);
            fields.TryGetValue("contact", out contact);
            var snapshot = new DiagnosticUploadRequest("screen-extension", AppVersion.Number, AppVersion.Channel,
                CollectDiagnosticJson(), note, contact);
            var body = diagnosticUploader.BuildPreviewJson(snapshot);
            string ticket = null;
            lock (diagnosticUploadGate)
            {
                pendingDiagnosticUpload = body.IsValid ? snapshot : null;
                diagnosticUploadTicket = ticket = body.IsValid ? Guid.NewGuid().ToString("N") : null;
                diagnosticUploadExpires = DateTime.UtcNow.AddMinutes(5);
            }
            Reply(response, json.Serialize(new { preview = body, ticket }));
            return;
        }

        string approved;
        fields.TryGetValue("ticket", out approved);
        DiagnosticUploadRequest upload = null;
        lock (diagnosticUploadGate)
        {
            if (approved != null && approved == diagnosticUploadTicket)
            {
                if (DateTime.UtcNow < diagnosticUploadExpires) upload = pendingDiagnosticUpload;
                pendingDiagnosticUpload = null;
                diagnosticUploadTicket = null;
            }
        }
        if (upload == null)
        {
            ReplyError(response, 409, "diagnostic_preview_expired", "预览已失效，请重新生成预览。");
            return;
        }
        var result = diagnosticUploader.Upload(upload);
        Reply(response, json.Serialize(result));
    }

    private static void FinishAudioTiming(HttpListenerResponse response, AudioTiming timing, long start)
    {
        if (timing == null) return;
        timing.Add("total", start);
        response.Headers["Server-Timing"] = timing.Header;
    }

    private void Respond(HttpListenerContext context, long received = 0)
    {
        var response = context.Response;
        try
        {
            try { Handle(context, received); }
            catch (DisplayPreparationException)
            {
                ReplyError(response, 500, "internal_error", "控制台无法启动显示准备程序，请重试。");
            }
            catch (Exception error)
            {
                LogRequestFailure("control panel request failed: " + error.GetType().Name);
                ReplyError(response, 500);
            }
            response.Close();
        }
        catch (HttpListenerException error) { AbortResponse(response, error); }
        catch (IOException error) { AbortResponse(response, error); }
        catch (ObjectDisposedException error) { AbortResponse(response, error); }
    }

    private void Handle(HttpListenerContext context, long received)
    {
        var request = context.Request;
        var response = context.Response;
        response.Headers["Cache-Control"] = "no-store";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers["Content-Security-Policy"] =
            "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'unsafe-inline'; img-src 'self' blob:; frame-ancestors 'none'";
        if (request.UserHostName != (panelAuthority ?? "127.0.0.1:47998") || request.QueryString["key"] != token ||
            (request.Headers["Origin"] != null && request.Headers["Origin"] != Origin))
        {
            ReplyError(response, 403);
            return;
        }

        string route = request.Url.AbsolutePath;
        bool secondDisplay = request.QueryString["screen"] == "2";
        int slot = secondDisplay ? 2 : 1;
        AudioTiming audioTiming = null;
        long routeStart = 0;
        if (route == "/audio-mode" && request.QueryString["timing"] == "1")
        {
            routeStart = Stopwatch.GetTimestamp();
            audioTiming = new AudioTiming();
            if (received != 0) audioTiming.Add("dispatch", received);
        }
        if (request.HttpMethod == "GET")
        {
            switch (route)
            {
                case "/":
                    if (request.QueryString["timing"] == "1")
                        response.Headers["Server-Timing"] = "httpReady;dur=" +
                            httpReadyMilliseconds.ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
                    Reply(response, Encoding.UTF8.GetBytes(File.ReadAllText(Path.Combine(Path.GetDirectoryName(typeof(ControlPanel).Assembly.Location), "ControlPanel.html")).Replace("__BUILD_VERSION__", AppVersion.Number).Replace("__OS_BUILD__", WindowsEnvironment.Build().ToString())), "text/html; charset=utf-8");
                    return;
                case "/panel-page":
                    WatchPanelPage(request.QueryString["page"], response);
                    return;
                case "/diagnostics":
                    response.Headers["Content-Disposition"] = "attachment; filename=TabletDisplay-diagnostics.json";
                    Reply(response, CollectDiagnosticJson());
                    return;
                case "/update":
                    Reply(response, new JavaScriptSerializer().Serialize(releaseUpdate.Describe()));
                    return;
                case "/camera-addon":
                    Reply(response, new JavaScriptSerializer().Serialize(owner.CameraAddon.Describe()));
                    return;
                case "/mic-addon":
                    if (owner.MicReturn != null) owner.MicReturn.ValidateActiveRoute();
                    Reply(response, new JavaScriptSerializer().Serialize(new {
                        addon = owner.MicAddon == null ? null : owner.MicAddon.Describe(),
                        mic = owner.MicReturn == null ? null : owner.MicReturn.DescribeUiState()
                    }));
                    return;
                case "/state":
                    Interlocked.Exchange(ref lastPage, System.Diagnostics.Stopwatch.GetTimestamp());
                    string secondaryDisplay = ReadSecondaryDisplay();
                    string display = ReadPrimaryDisplay(secondaryDisplay);
                    var main = ScreenArrangement.Read(Screen.PrimaryScreen.DeviceName);
                    int refreshRate;
                    var second = ScreenArrangement.Read(display, out refreshRate);
                    var primaryDevice = owner.GetDeviceState(1);
                    var secondaryDevice = owner.GetDeviceState(2);
                    if (primaryDevice.Available) nearby.OnConnected(1, primaryDevice.Id, true);
                    if (secondaryDevice.Available) nearby.OnConnected(2, secondaryDevice.Id, ReadAudioBinding() == null);
                    var state = DeviceProperties(primaryDevice);
                    var state2 = DeviceProperties(secondaryDevice);
                    state["displayMode"] = ReadDisplayMode(1, primaryDevice, display, main);
                    state2["displayMode"] = ReadDisplayMode(2, secondaryDevice, secondaryDisplay, main);
                    state["captureBinding"] = recoveries[0].Status;
                    state2["captureBinding"] = recoveries[1].Status;
                    state["secondary"] = state2;
                    state["address"] = owner.LocalAddress;
                    state["version"] = AppVersion.Number;
                    state["streamingPort"] = primaryBasePort;
                    int osBuild = WindowsEnvironment.Build();
                    state["osBuild"] = osBuild;
                    state["supportLevel"] = WindowsEnvironment.SupportLevel(WindowsEnvironment.NativeArchitecture(),
                        osBuild, hostIsolation == "coexist" || hostIsolation == "dedicated");
                    state["cameraAddon"] = owner.CameraAddon.Describe();
                    if (owner.MicReturn != null) owner.MicReturn.ValidateActiveRoute();
                    state["micAddon"] = owner.MicAddon == null ? null : owner.MicAddon.Describe();
                    state["mic"] = owner.MicReturn == null ? null : owner.MicReturn.DescribeUiState();
                    state["startupPending"] = owner.StartupPending;
                    state["startupFailed"] = owner.StartupFailed;
                    state["startupMessage"] = owner.StartupMessage;
                    state["reconnectStage"] = reconnectStage;
                    state["refreshRate"] = refreshRate;
                    state["main"] = Rect(main);
                    state["extended"] = Rect(second);
                    state["display"] = display;
                    state["canRepositionIdleDisplays"] = true;
                    state["layout"] = ReadDesktopLayout(display, secondaryDisplay, primaryDevice.Name, secondaryDevice.Name);
                    state["orphanedDisplays"] = DescribeOrphanedDisplays();
                    Reply(response, new JavaScriptSerializer().Serialize(state));
                    return;
                case "/audio-mode":
                    var description = DescribeAudioMode(audioTiming, true);
                    if (description == null)
                    {
                        ReplyError(response, 503);
                        return;
                    }
                    if (audioTiming != null) audioTiming.Add("describe", routeStart);
                    FinishAudioTiming(response, audioTiming, routeStart);
                    Reply(response, new JavaScriptSerializer().Serialize(description));
                    return;
                case "/frame":
                    byte[] frame = owner.GetFrame(slot);
                    if (frame == null) response.StatusCode = 204;
                    else Reply(response, frame, "image/jpeg");
                    return;
                case "/resolution":
                    HandleResolution(request, response, slot, false);
                    return;
                case "/pair":
                    RelayPairing(response, null, secondDisplay: secondDisplay);
                    return;
                case "/paired-devices":
                    RelayPairing(response, null, upstreamPath: "/api/clients/list", secondDisplay: secondDisplay);
                    return;
                case "/paired-devices/names":
                    Reply(response, new JavaScriptSerializer().Serialize(ReadDeviceNames()));
                    return;
            }
        }
        else if (request.HttpMethod == "POST")
        {
            switch (route)
            {
                case "/displays/orphans/cleanup":
                    if (request.Headers["Origin"] != Origin)
                    {
                        ReplyError(response, 403);
                        return;
                    }
                    ReplyDeviceAction(response, () => {
                        int removed = CleanOrphanedDisplays(false);
                        if (removed >= 0 && !OrphanCleanupProtected(false))
                            DisableMttAdapterIfIdle();
                        return new { removed = Math.Max(0, removed), deferred = removed < 0 };
                    });
                    return;
                case "/diagnostics/upload-preview":
                case "/diagnostics/upload":
                    if (request.Headers["Origin"] != Origin)
                    {
                        ReplyError(response, 403);
                        return;
                    }
                    HandleDiagnosticUpload(context, route == "/diagnostics/upload-preview");
                    return;
                case "/panel-page":
                    ReleasePanelPage(request.QueryString["page"]);
                    response.StatusCode = 204;
                    return;
                case "/devices/scan":
                    ReplyDeviceAction(response, () => {
                        string transport = request.QueryString["transport"];
                        IPAddress localAddress = IPAddress.Parse(owner.LocalAddress);
                        NearbyDevices.Device[] found = string.IsNullOrEmpty(transport) || transport == "all"
                            ? nearby.ScanAll(localAddress)
                            : nearby.Scan(localAddress, transport == "usb");
                        return new { devices = found };
                    });
                    return;
                case "/devices/connect":
                    Guid discoveredId;
                    if (!Guid.TryParseExact(request.QueryString["id"], "D", out discoveredId))
                    {
                        ReplyError(response, 400);
                        return;
                    }
                    ReplyDeviceAction(response, () => new {
#if PANEL_HTTP_CHECKS
                        slot = ConnectFixture != null ? ConnectFixture(discoveredId) : ConnectDevice(discoveredId)
#else
                        slot = ConnectDevice(discoveredId)
#endif
                    });
                    return;
                case "/audio-mode":
                    string mode = request.QueryString["mode"];
                    string audioDevice = request.QueryString["id"];
                    if (mode != "both" && mode != "host" && mode != "follow")
                    {
                        ReplyError(response, 400);
                        return;
                    }
                    ReplyDeviceAction(response, () => {
                        try { return ChangeAudioMode(slot, audioDevice, mode, audioTiming); }
                        finally { FinishAudioTiming(response, audioTiming, routeStart); }
                    });
                    return;
                case "/invite":
                    lock (displayLifecycle)
                    {
                        if (ReadFollow(settings => settings.Enabled && !settings.IsLiveSwitch) || ReadAudioBinding() != null)
                            ReplyDeviceAction(response, () => { throw new InvalidOperationException(
                                "请从设备列表连接。声音跟随一次只支持一台副屏。"); });
                        else ReplyDeviceAction(response, () => {
                            RequireDisplayPreparationAvailable();
                            var result = ExecuteDisplayScript("launch.ps1", "-Invite");
                            ProtectPreparedDisplays();
                            return result;
                        });
                    }
                    return;
                case "/second-display":
                    lock (displayLifecycle)
                    {
                        if (ReadFollow(settings => settings.Enabled && !settings.IsLiveSwitch) || IsPrimaryTargetBorrowed())
                            ReplyDeviceAction(response, () => { throw new InvalidOperationException(
                                "请从设备列表连接，由控制台检查专用端点。"); });
                        else ReplyDeviceAction(response, () => {
                            RequireDisplayPreparationAvailable();
                            var result = ExecuteDisplayScript("Start-SecondDisplay.ps1", "-RetainDisplay");
                            ProtectPreparedDisplays();
                            return result;
                        });
                    }
                    return;
                case "/second-display/stop":
                    lock (displayLifecycle)
                        ReplyDeviceAction(response, () => {
                            RequireDisplayPreparationAvailable();
                            return ExecuteDisplayScript("Start-SecondDisplay.ps1", "-Stop");
                        });
                    return;
                case "/paired-devices/name":
                    Guid namedDevice;
                    string displayName = (request.QueryString["name"] ?? "").Trim();
                    if (!Guid.TryParseExact(request.QueryString["id"], "D", out namedDevice) ||
                        displayName.Length == 0 || displayName.Length > 40 || Regex.IsMatch(displayName, @"[\p{Cc}]"))
                    {
                        ReplyError(response, 400);
                        return;
                    }
                    var names = ReadDeviceNames();
                    names[namedDevice.ToString("D")] = displayName;
                    Directory.CreateDirectory(Path.GetDirectoryName(DeviceNamesPath));
                    File.WriteAllText(DeviceNamesPath, new JavaScriptSerializer().Serialize(names), Encoding.UTF8);
                    response.StatusCode = 204;
                    return;
                case "/paired-devices/unpair":
                    Guid deviceId;
                    if (!Guid.TryParseExact(request.QueryString["id"], "D", out deviceId))
                    {
                        ReplyError(response, 400);
                        return;
                    }
                    RelayPairing(response, new JavaScriptSerializer().Serialize(new {
                        uuid = request.QueryString["id"]
                    }), upstreamPath: "/api/clients/unpair", secondDisplay: secondDisplay);
                    return;
                case "/pair-access":
                    if (!File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "existing-sunshine.json")) ||
                        request.ContentLength64 <= 0 || request.ContentLength64 > 4096)
                    {
                        ReplyError(response, 400);
                        return;
                    }
                    System.Collections.Specialized.NameValueCollection credentials;
                    using (var reader = new StreamReader(request.InputStream, Encoding.UTF8))
                        credentials = System.Web.HttpUtility.ParseQueryString(reader.ReadToEnd());
                    string username = credentials["username"] ?? "";
                    string password = credentials["password"] ?? "";
                    if (username.Length == 0 || username.Contains(":") || password.Length == 0)
                    {
                        ReplyError(response, 400);
                        return;
                    }
                    RelayPairing(response, null, BasicAuthorization(username + ":" + password));
                    return;
                case "/pair":
                    if (request.ContentLength64 <= 0 || request.ContentLength64 > 1024)
                    {
                        ReplyError(response, 400);
                        return;
                    }
                    System.Collections.Specialized.NameValueCollection fields;
                    using (var reader = new StreamReader(request.InputStream, Encoding.UTF8))
                        fields = System.Web.HttpUtility.ParseQueryString(reader.ReadToEnd());
                    string pin = fields["pin"] ?? "";
                    string id = fields["id"] ?? "";
                    string pairingName = (fields["name"] ?? "").Trim();
                    if (!Regex.IsMatch(pin, @"\A[0-9]{4}\z") || !Regex.IsMatch(id, @"\A[0-9a-fA-F]{32}\z") ||
                        pairingName.Length > 40 || Regex.IsMatch(pairingName, @"[\p{Cc}]"))
                    {
                        ReplyError(response, 400);
                        return;
                    }
                    RelayPairing(response, new JavaScriptSerializer().Serialize(new {
                        pin = pin, pairing_id = id, name = pairingName.Length == 0 ? "未命名设备" : pairingName
                    }), secondDisplay: secondDisplay);
                    return;
                case "/update/check":
                case "/update/check-beta":
                case "/update/defer":
                case "/update/ignore":
                case "/update/apply":
                    if (route == "/update/ignore" && request.Headers["Origin"] != Origin)
                    {
                        ReplyError(response, 403);
                        return;
                    }
                    if (route == "/update/check" || route == "/update/check-beta")
                        releaseUpdate.BeginCheck(true, route == "/update/check-beta");
                    else if (route == "/update/defer") releaseUpdate.Defer(request.QueryString["version"]);
                    else if (route == "/update/ignore") releaseUpdate.Ignore(request.QueryString["version"]);
                    else releaseUpdate.BeginApply(request.QueryString["version"]);
                    Reply(response, new JavaScriptSerializer().Serialize(releaseUpdate.Describe()));
                    return;
                case "/camera-addon/install":
                    owner.CameraAddon.BeginInstall();
                    response.StatusCode = 202;
                    return;
                case "/mic-addon/install":
                case "/mic-addon/uninstall":
                case "/mic/session":
                    if (request.Headers["Origin"] != Origin)
                    {
                        ReplyError(response, 403);
                        return;
                    }
                    HandleMicPost(request, response, route);
                    return;
                case "/camera":
                    int command;
                    if (!int.TryParse(request.QueryString["command"], out command) || command < 0 || command > 3)
                    {
                        ReplyError(response, 400);
                        return;
                    }
                    Interlocked.Exchange(ref lastPage, System.Diagnostics.Stopwatch.GetTimestamp());
                    bool cameraChanged = owner.SetCamera(slot, command);
                    if (cameraChanged && command == 1) lease.Change(500, 500);
                    else if (!owner.CameraEnabled && owner.CameraAddon.Ready) lease.Change(Timeout.Infinite, Timeout.Infinite);
                    if (cameraChanged) response.StatusCode = 204;
                    else ReplyError(response, 409);
                    return;
                case "/audio":
                    bool play;
                    if (!bool.TryParse(request.QueryString["enabled"], out play))
                    {
                        ReplyError(response, 400);
                        return;
                    }
                    if (owner.SetAudioMode(slot, play)) response.StatusCode = 204;
                    else ReplyError(response, 409);
                    return;
                case "/disconnect":
                    Guid disconnectId;
                    if (!Guid.TryParseExact(request.QueryString["id"], "D", out disconnectId))
                    {
                        ReplyError(response, 400);
                        return;
                    }
                    if (owner.Disconnect(slot, disconnectId.ToString("D"))) response.StatusCode = 204;
                    else ReplyError(response, 409);
                    return;
                case "/touch":
                    bool enabled;
                    if (!bool.TryParse(request.QueryString["trackpad"], out enabled))
                    {
                        ReplyError(response, 400);
                        return;
                    }
                    if (owner.SetTrackpadMode(slot, enabled)) response.StatusCode = 204;
                    else ReplyError(response, 409);
                    return;
                case "/stream":
                    int width, height, fps;
                    if (!int.TryParse(request.QueryString["width"], out width) ||
                        !int.TryParse(request.QueryString["height"], out height) ||
                        !int.TryParse(request.QueryString["fps"], out fps) ||
                        !((width == 1280 && height == 720) || (width == 1920 && height == 1080) ||
                          (width == 2560 && height == 1440)) || (fps != 30 && fps != 60))
                    {
                        ReplyError(response, 400);
                        return;
                    }
                    if (owner.SetStreamMode(slot, width, height, fps)) response.StatusCode = 204;
                    else ReplyError(response, 409);
                    return;
                case "/layout":
                    lock (displayLifecycle)
                    {
                        if (idleCleanupActive) ReplyError(response, 409, "layout_changed", "Windows 屏幕配置已变化，请重新排列。");
                        else ApplyDesktopLayout(request, response);
                    }
                    return;
                case "/resolution":
                    HandleResolution(request, response, slot, true);
                    return;
            }
        }
        ReplyError(response, 404);
    }

    private sealed class SecondaryRuntime
    {
        public string target { get; set; }
        public int processId { get; set; }
        public long started { get; set; }
        public string audioEndpoint { get; set; }
        public bool primaryIdentity { get; set; }
        public string identityToken { get; set; }
        public bool borrowedPrimaryTarget { get; set; }
        public bool retainDisplay { get; set; }
        public string display { get; set; }
        public string displayId { get; set; }
    }

    private sealed class BorrowedDisplaySnapshot
    {
        public string Target;
        public string Display;
        public Rectangle Bounds;
        public int RefreshRate;
        public DisplayPaths.DesktopLayout Layout;
    }

    private static SecondaryRuntime ReadSecondaryRuntime()
    {
        try
        {
            string path = Path.Combine(SecondaryRuntimeDirectory, "runtime.json");
            if (!File.Exists(path)) return null;
            var runtime = new JavaScriptSerializer().Deserialize<SecondaryRuntime>(File.ReadAllText(path));
            Guid captureId;
            if (runtime == null || runtime.processId <= 0 || string.IsNullOrWhiteSpace(runtime.display) ||
                !Guid.TryParse(runtime.displayId, out captureId)) return null;
            return runtime;
        }
        catch (IOException) { return null; }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    private static bool IsPrimaryTargetBorrowed()
    {
        var runtime = ReadSecondaryRuntime();
        return runtime != null && runtime.borrowedPrimaryTarget;
    }

    private static string ReadSecondaryDisplay()
    {
        try
        {
            string path = Path.Combine(SecondaryRuntimeDirectory, "runtime.json");
            var runtime = ReadSecondaryRuntime();
            if (runtime == null) return null;
            if (!string.IsNullOrEmpty(runtime.target))
                return TabletDisplay.DisplayPaths.ActiveVirtualDisplay(runtime.target);
            using (var process = Process.GetProcessById(runtime.processId))
            {
                string expected = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "live-audio-host", "sunshine.exe");
                return string.Equals(process.MainModule.FileName, expected, StringComparison.OrdinalIgnoreCase) &&
                    process.StartTime.ToUniversalTime() <= File.GetLastWriteTimeUtc(path) ? runtime.display : null;
            }
        }
        catch (IOException) { return null; }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    private string ReadPrimaryDisplay(string secondaryDisplay)
    {
        string target = primaryTarget;
        if (target != null)
        {
            var secondary = ReadSecondaryRuntime();
            if (secondary != null && string.Equals(DisplayPaths.CanonicalTarget(target),
                DisplayPaths.CanonicalTarget(secondary.target), StringComparison.OrdinalIgnoreCase)) return null;
            return DisplayPaths.ActiveVirtualDisplay(target);
        }
        string display = ScreenArrangement.FindExtendedDisplay();
        if (secondaryDisplay == null || !string.Equals(display, secondaryDisplay, StringComparison.OrdinalIgnoreCase))
            return display;
        var candidates = ScreenArrangement.MovableDisplays()
            .Where(candidate => !string.Equals(candidate, secondaryDisplay, StringComparison.OrdinalIgnoreCase)).ToArray();
        return candidates.Length == 1 ? candidates[0] : null;
    }

    private Rectangle ReadStreamCapture(int slot)
    {
        lock (captureLock) return ReadStreamCaptureCore(slot);
    }

    private Rectangle ReadStreamCaptureCore(int slot)
    {
        int index = slot - 1;
        DateTime now = DateTime.UtcNow;
        if (now - captureChecked[index] < TimeSpan.FromSeconds(1)) return lastCapture[index];
        captureChecked[index] = now;
        lastCapture[index] = Rectangle.Empty;
        captureBackends[index] = null;
        observedCaptureRebuilds[index] = 0;
        string log = slot == 1 ? primaryLog : Path.Combine(
            ReadAudioBinding() == null ? SecondaryRuntimeDirectory : AudioCaptureData, "sunshine.log");
        if (string.IsNullOrEmpty(log)) return Rectangle.Empty;
        try
        {
            using (var file = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(file))
            {
                file.Seek(Math.Max(0L, file.Length - 65536L), SeekOrigin.Begin);
                string tail = reader.ReadToEnd();
                int connected = tail.LastIndexOf("CLIENT CONNECTED", StringComparison.Ordinal);
                int disconnected = tail.LastIndexOf("CLIENT DISCONNECTED", StringComparison.Ordinal);
                if (connected < 0 || disconnected > connected) return Rectangle.Empty;
                var capture = DiagnosticReport.ParseCapture(tail.Substring(connected));
                captureBackends[index] = capture.Backend;
                observedCaptureRebuilds[index] = capture.Rebuilds;
                if (!capture.Bounds.IsEmpty)
                {
                    var desktop = SystemInformation.VirtualScreen;
                    lastCapture[index] = new Rectangle(capture.Bounds.X + desktop.X, capture.Bounds.Y + desktop.Y,
                        capture.Bounds.Width, capture.Bounds.Height);
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return lastCapture[index];
    }

    private object[] DescribeCapture(DisplayPaths.DesktopLayout layout)
    {
        var secondary = ReadSecondaryRuntime();
        string executable = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "live-audio-host", "sunshine.exe");
        return Enumerable.Range(1, 2).Select(slot => {
            Rectangle capture;
            string backend;
            int rebuilds;
            lock (captureLock)
            {
                capture = ReadStreamCaptureCore(slot);
                backend = captureBackends[slot - 1];
                rebuilds = observedCaptureRebuilds[slot - 1];
            }
            return DiagnosticReport.DescribeCapture(slot, layout, capture, backend, rebuilds,
                layout.FindTarget(ReadSlotTarget(slot)), recoveries[slot - 1].Status,
                recoveries[slot - 1].Rebuilds, DiagnosticReport.HostGeneration(executable, slot,
                    secondary == null ? (int?)null : secondary.processId, secondary == null ? 0 : secondary.started));
        }).ToArray();
    }

    private string ReadDisplayMode(int slot, CameraPreview.DeviceState device, string source, Rectangle main)
    {
        if (!device.Available && !device.Legacy)
            return null;
        Rectangle independent = ScreenArrangement.Read(source);
        bool extended = !independent.IsEmpty && !independent.IntersectsWith(main) &&
            ScreenArrangement.MovableDisplays().Contains(source);
        Rectangle capture = ReadStreamCapture(slot);
        string target = ReadSlotTarget(slot);
        if (target != null && DisplayPaths.HasClonedVirtualOutput(slot == 2 || IsManagedDisplay(), target, null))
            return "duplicate";
        if (!capture.IsEmpty && capture == main) return "primary";
        if (extended && (capture.IsEmpty || capture == independent)) return "extended";
        return capture.IsEmpty ? "unknown" : "other";
    }

    private string ReadSlotTarget(int slot)
    {
        if (slot == 1) return IsPrimaryTargetBorrowed() ? null : primaryTarget;
        var runtime = ReadSecondaryRuntime();
        return runtime == null ? null : runtime.target;
    }

    internal static bool ShouldRestoreTarget(bool resumed, bool occupied, bool wasIndependent, bool isMissing)
    {
        return resumed && occupied && wasIndependent && isMissing;
    }

    private void HandleMicPost(HttpListenerRequest request, HttpListenerResponse response, string route)
    {
        var json = new JavaScriptSerializer();
        if (owner.MicAddon == null || owner.MicReturn == null)
        {
            ReplyError(response, 503);
            return;
        }
        if (route == "/mic-addon/install" || route == "/mic-addon/uninstall")
        {
            bool started = route == "/mic-addon/install" ? owner.MicAddon.BeginInstall() : owner.MicAddon.BeginUninstall();
            string description = json.Serialize(owner.MicAddon.Describe());
            response.StatusCode = started ? 202 : 409;
            if (!started)
            {
                var fields = json.Deserialize<Dictionary<string, object>>(description);
                fields["code"] = "mic_addon_conflict";
                if (string.IsNullOrWhiteSpace(fields["message"] as string))
                    fields["message"] = "麦克风插件当前无法执行此操作，请稍后重试。";
                description = json.Serialize(fields);
            }
            Reply(response, description);
            return;
        }

        string action = (request.QueryString["action"] ?? "").Trim().ToLowerInvariant();
        if (action == "stop" || action == "mute")
        {
            owner.MicReturn.StopSession(true, action == "mute");
            Reply(response, json.Serialize(new { ok = true, mic = owner.MicReturn.DescribeUiState() }));
            return;
        }
        if (action == "gain")
        {
            double gainDb;
            if (!double.TryParse(request.QueryString["gainDb"], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out gainDb))
            {
                ReplyError(response, 400);
                return;
            }
            owner.MicReturn.SetGainDb(gainDb);
            Reply(response, json.Serialize(new { ok = true, mic = owner.MicReturn.DescribeUiState() }));
            return;
        }
        if (action == "select")
        {
            int parsedSlot;
            int? preferredSlot = int.TryParse(request.QueryString["screen"], out parsedSlot) ? (int?)parsedSlot : null;
            owner.MicReturn.SelectPreferences(preferredSlot, request.QueryString["deviceId"], request.QueryString["endpoint"]);
            Reply(response, json.Serialize(new { ok = true, mic = owner.MicReturn.DescribeUiState() }));
            return;
        }
        if (action == "start" || action == "prepare")
        {
            int targetSlot;
            CameraPreview.DeviceState targetDevice = ResolveMicSourceDevice(request.QueryString["screen"], request.QueryString["deviceId"], out targetSlot);
            if (targetDevice == null || !targetDevice.Available)
            {
                response.StatusCode = 409;
                Reply(response, json.Serialize(new {
                    accepted = false,
                    code = "device_invalidated",
                    errorCode = "device_invalidated",
                    message = "请先连接一台安卓扩展设备，再点击开启麦克风。",
                    mic = owner.MicReturn.DescribeUiState()
                }));
                return;
            }
            var result = owner.MicReturn.PrepareSession(
                targetSlot,
                targetDevice.Id,
                request.QueryString["endpoint"],
                (fp, tok) => owner.RequestMic(targetSlot, fp, tok));
            response.StatusCode = result.Accepted ? 200 : 409;
            Reply(response, json.Serialize(new {
                accepted = result.Accepted,
                code = result.ErrorCode,
                errorCode = result.ErrorCode,
                message = result.Message,
                slot = result.Slot,
                mic = owner.MicReturn.DescribeUiState()
            }));
            return;
        }
        ReplyError(response, 400);
    }

    private CameraPreview.DeviceState ResolveMicSourceDevice(string requestedScreen, string requestedDeviceId, out int slot)
    {
        var primary = owner.GetDeviceState(1);
        var secondary = owner.GetDeviceState(2);
        int parsed;
        if (int.TryParse(requestedScreen, out parsed) && (parsed == 1 || parsed == 2))
        {
            slot = parsed;
            var explicitDev = parsed == 1 ? primary : secondary;
            if (explicitDev.Available) return explicitDev;
        }
        if (!string.IsNullOrWhiteSpace(requestedDeviceId))
        {
            if (primary.Available && string.Equals(primary.Id, requestedDeviceId, StringComparison.OrdinalIgnoreCase)) { slot = 1; return primary; }
            if (secondary.Available && string.Equals(secondary.Id, requestedDeviceId, StringComparison.OrdinalIgnoreCase)) { slot = 2; return secondary; }
        }
        var prefs = owner.MicReturn.GetPreferencesSnapshot();
        if (!string.IsNullOrWhiteSpace(prefs.PreferredSourceDeviceId))
        {
            if (primary.Available && string.Equals(primary.Id, prefs.PreferredSourceDeviceId, StringComparison.OrdinalIgnoreCase)) { slot = 1; return primary; }
            if (secondary.Available && string.Equals(secondary.Id, prefs.PreferredSourceDeviceId, StringComparison.OrdinalIgnoreCase)) { slot = 2; return secondary; }
        }
        if (prefs.PreferredSlot == 2 && secondary.Available) { slot = 2; return secondary; }
        if (primary.Available) { slot = 1; return primary; }
        if (secondary.Available) { slot = 2; return secondary; }
        slot = 0;
        return null;
    }

    private static Dictionary<string, object> DeviceProperties(CameraPreview.DeviceState device)
    {
        return new Dictionary<string, object> {
            { "available", device.Available }, { "legacy", device.Legacy }, { "device", device.Name },
            { "deviceId", device.Id }, { "canDisconnect", device.CanDisconnect }, { "canMic", device.CanMic },
            { "usesUsbNetwork", device.UsesUsbNetwork },
            { "enabled", device.Enabled }, { "switchable", device.Switchable },
            { "receiving", device.Receiving }, { "denied", device.Denied }, { "trackpad", device.Trackpad },
            { "audio", device.Audio }, { "savedAudio", device.SavedAudio },
            { "activeMode", Mode(device.Active) }, { "savedMode", Mode(device.Saved) }
        };
    }

    private static void LogRequestFailure(string message)
    {
#if PANEL_HTTP_CHECKS
        if (RequestLogFixture != null)
        {
            RequestLogFixture(message);
            return;
        }
#endif
        NearbyDevices.LogReconnect(message);
    }

    private static void ReplyDeviceAction(HttpListenerResponse response, Func<object> action)
    {
        try { Reply(response, new JavaScriptSerializer().Serialize(action())); }
        catch (InvalidOperationException error)
        {
            ReplyError(response, 409, "device_action_conflict", error.Message);
        }
        catch (System.Net.Sockets.SocketException)
        {
            ReplyError(response, 503, "device_network_unavailable", "暂时无法访问设备所在网络。");
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            int code = error.NativeErrorCode;
            LogRequestFailure("display/device action Win32 error " + code);
            ReplyError(response, 500, "display_config_error_" + code,
                "Windows 显示配置操作失败（Win32 错误码 " + code + "），请刷新后重试或在 Windows 显示设置中检查副屏状态。");
        }
    }

    private bool HasStreamForUpdate()
    {
        return HasControlViewer(1) || HasControlViewer(2) ||
            nearby.HasPendingConnection(1) || nearby.HasPendingConnection(2) ||
            HasStreamTransportOnPort(ReadConfiguredBasePort(primaryConfigPath, primaryBasePort) + 9) ||
            HasActiveStreamTransport(1) || HasActiveStreamTransport(2);
    }

    private bool IsSlotOccupied(int slot)
    {
        return HasControlViewer(slot) || HasActiveStreamTransport(slot);
    }

    private bool HasControlViewer(int slot)
    {
        var state = owner.GetDeviceState(slot);
        return state.Available || state.Legacy;
    }

    private bool HasActiveStreamTransport(int slot)
    {
        // The host can keep its Desktop application open after the viewer
        // disconnects. The video/control/audio UDP listeners track streaming.
        return HasStreamTransportOnPort((slot == 1 ? primaryBasePort : secondaryBasePort) + 9);
    }

    private static bool HasStreamTransportOnPort(int videoPort)
    {
        try
        {
            return IPGlobalProperties.GetIPGlobalProperties().GetActiveUdpListeners()
                .Any(listener => listener.Port >= videoPort && listener.Port <= videoPort + 2);
        }
        catch (NetworkInformationException) { return true; }
    }

    private XmlElement ReadHostInfo(int slot)
    {
        var request = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" +
            (slot == 1 ? primaryBasePort.ToString(CultureInfo.InvariantCulture) : secondaryBasePort.ToString(CultureInfo.InvariantCulture)) + "/serverinfo");
        request.Proxy = null;
        request.Timeout = request.ReadWriteTimeout = 600;
        try
        {
            using (var response = request.GetResponse())
            using (var body = response.GetResponseStream())
            {
                var xml = new XmlDocument { XmlResolver = null };
                xml.Load(body);
                return xml.DocumentElement;
            }
        }
        catch (WebException) { return null; }
        catch (XmlException) { return null; }
    }

    private string FindPrimaryTarget()
    {
        if (primaryTarget != null) return primaryTarget;
        string display = ReadPrimaryDisplay(ReadSecondaryDisplay());
        primaryTarget = TabletDisplay.DisplayPaths.VirtualTarget(display, IsManagedDisplay());
        if (primaryTarget != null && IsManagedDisplay())
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(PrimaryTargetPath));
                File.WriteAllText(PrimaryTargetPath, primaryTarget);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return primaryTarget;
    }

    private static bool IsManagedDisplay()
    {
        return File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "managed.json"));
    }

    private static string ReadAudioBinding()
    {
        bool primaryIdentity, borrowedPrimary;
        string boundTarget, identityToken;
        return ReadAudioBinding(out primaryIdentity, out borrowedPrimary, out boundTarget, out identityToken);
    }

    private static string ReadAudioBinding(out bool primaryIdentity)
    {
        bool borrowedPrimary;
        string boundTarget, identityToken;
        return ReadAudioBinding(out primaryIdentity, out borrowedPrimary, out boundTarget, out identityToken);
    }

    private static string ReadAudioBinding(out bool primaryIdentity, out bool borrowedPrimary,
        out string boundTarget, out string identityToken)
    {
        primaryIdentity = false;
        borrowedPrimary = false;
        boundTarget = null;
        identityToken = null;
        try
        {
            var runtime = ReadSecondaryRuntime();
            if (runtime == null || !AudioFollowDisplay.ValidEndpoint(runtime.audioEndpoint)) return null;
            using (var process = Process.GetProcessById(runtime.processId))
            {
                if (process.StartTime.ToUniversalTime().Ticks != runtime.started ||
                    (!string.Equals(process.MainModule.FileName, AudioFollowDisplay.LiveHostPath, StringComparison.OrdinalIgnoreCase) &&
                     !string.Equals(process.MainModule.FileName, AudioFollowDisplay.LegacyHostPath, StringComparison.OrdinalIgnoreCase)))
                    return null;
                primaryIdentity = runtime.primaryIdentity;
                borrowedPrimary = runtime.borrowedPrimaryTarget;
                boundTarget = runtime.target;
                identityToken = runtime.identityToken;
                return runtime.audioEndpoint;
            }
        }
        catch (IOException) { return null; }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    private bool AudioFollowActive(string bound, string display)
    {
        if (bound == null || display == null || !audioFollow.AppliesTo(owner.GetDeviceState(2).Id) || !owner.GetDeviceState(2).Available ||
            !HasActiveStreamTransport(2) || IsSlotOccupied(1) || !AudioCaptureReady(bound))
            return false;
        var main = Screen.PrimaryScreen;
        Rectangle bounds = ScreenArrangement.Read(display);
        return main != null && !bounds.IsEmpty && !main.Bounds.IntersectsWith(bounds) &&
            ScreenArrangement.MovableDisplays().Contains(display) &&
            ReadStreamCapture(2) == bounds;
    }

    private static bool AudioCaptureReady(string endpoint)
    {
        try
        {
            using (var stream = new FileStream(Path.Combine(AudioCaptureData, "sunshine.log"),
                FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                // The optional log is rotated before launch. Keep the full connection
                // history to reject concurrent sessions, and fail closed on oversized logs.
                if (stream.Length > 1024 * 1024) return false;
                using (var reader = new StreamReader(stream))
                {
                    string log = reader.ReadToEnd();
                    return log.Length <= 1024 * 1024 && AudioFollowDisplay.CaptureReady(log, endpoint);
                }
            }
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private sealed class LiveSlotAudioState
    {
        public string Engine;
        public string DeviceId;
        public object SessionRef;
        public long SessionId;
        public string Mode;
        public string ActiveMode;
        public string ActiveSink;
        public long SwitchGeneration;
        public bool HostVerified;
        public bool AuthRequired;
        public string Diagnostic;
        public DateTime CheckedUtc;
    }

    private static int ReadConfiguredBasePort(string configPath, int fallbackPort)
    {
        if (string.IsNullOrWhiteSpace(configPath) || !File.Exists(configPath)) return fallbackPort;
        try
        {
            foreach (string line in File.ReadAllLines(configPath))
            {
                var match = Regex.Match(line, @"^\s*port\s*=\s*(\d+)\s*(?:#.*)?$");
                int parsed;
                if (match.Success && int.TryParse(match.Groups[1].Value, out parsed) && parsed >= 1024 && parsed <= 65534)
                    return parsed;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return fallbackPort;
    }

    private LiveHostEndpoint ResolveLiveHostEndpoint(int slot)
    {
        string directory = AppDomain.CurrentDomain.BaseDirectory;
        bool secondDisplay = slot == 2;
        if (secondDisplay)
        {
            string secondary = SecondaryRuntimeDirectory;
            if (!File.Exists(Path.Combine(secondary, "runtime.json"))) return null;
            string certPath = Path.Combine(secondary, "certificate.pem");
            string secretPath = Path.Combine(secondary, "pairing-secret");
            string authorization = null;
            try
            {
                if (File.Exists(secretPath))
                {
                    byte[] password = ProtectedData.Unprotect(
                        Convert.FromBase64String(File.ReadAllText(secretPath)), null, DataProtectionScope.CurrentUser);
                    authorization = BasicAuthorization("tabletdisplay:" + Encoding.UTF8.GetString(password));
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (CryptographicException) { }
            catch (FormatException) { }
            return new LiveHostEndpoint
            {
                Slot = 2,
                BasePort = secondaryBasePort,
                CertificatePath = certPath,
                Authorization = authorization
            };
        }

        string managedPath = Path.Combine(directory, "managed.json");
        bool managed = File.Exists(managedPath);
        string settingsPath = managed ? managedPath : Path.Combine(directory, "existing-sunshine.json");
        if (!File.Exists(settingsPath)) return null;

        string certificatePath = null;
        try
        {
            var settings = new JavaScriptSerializer().Deserialize<Dictionary<string, string>>(File.ReadAllText(settingsPath));
            if (settings != null) settings.TryGetValue("sunshineCertificate", out certificatePath);
        }
        catch (IOException) { return null; }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }

        string auth = null;
        try
        {
            if (managed)
            {
                string secretPath = Path.Combine(directory, "pairing-secret");
                if (File.Exists(secretPath))
                {
                    byte[] password = ProtectedData.Unprotect(
                        Convert.FromBase64String(File.ReadAllText(secretPath)), null, DataProtectionScope.CurrentUser);
                    auth = BasicAuthorization("tabletdisplay:" + Encoding.UTF8.GetString(password));
                }
            }
            else
            {
                auth = existingSunshineAuthorization;
                if (auth == null)
                {
                    string savedAuth = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "TabletDisplay", "existing-pairing-access");
                    if (File.Exists(savedAuth))
                    {
                        byte[] encrypted = Convert.FromBase64String(File.ReadAllText(savedAuth));
                        byte[] credentials = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
                        auth = BasicAuthorization(Encoding.UTF8.GetString(credentials));
                    }
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (CryptographicException) { }
        catch (FormatException) { }

        return new LiveHostEndpoint
        {
            Slot = 1,
            BasePort = primaryBasePort,
            CertificatePath = certificatePath,
            Authorization = auth
        };
    }

    private LiveSlotAudioState ProbeSlotLiveAudio(int slot, CameraPreview.DeviceState device, bool forceRefresh)
    {
        if (slot != 1 && slot != 2) return null;
        int idx = slot - 1;
        if (device == null || !device.Available || string.IsNullOrEmpty(device.Id))
        {
            liveSlotStates[idx] = null;
            return null;
        }
        var cached = liveSlotStates[idx];
        if (!forceRefresh && cached != null &&
            ReferenceEquals(cached.SessionRef, device.Session) &&
            string.Equals(cached.DeviceId, device.Id, StringComparison.OrdinalIgnoreCase) &&
            DateTime.UtcNow >= cached.CheckedUtc &&
            DateTime.UtcNow - cached.CheckedUtc < TimeSpan.FromSeconds(2))
        {
            return cached;
        }

        var endpoint = ResolveLiveHostEndpoint(slot);
        if (endpoint == null)
        {
            var missing = new LiveSlotAudioState
            {
                Engine = "unknown-host",
                DeviceId = device.Id,
                SessionRef = device.Session,
                HostVerified = false,
                Diagnostic = "无法读取主串流控制配置，无法确认宿主能力；为防止误断连已拒绝回落传统通道。",
                CheckedUtc = DateTime.UtcNow
            };
            Interlocked.CompareExchange(ref liveSlotStates[idx], missing, cached);
            return missing;
        }

        var query = liveAudioClient.QuerySessions(endpoint);
        var state = new LiveSlotAudioState
        {
            DeviceId = device.Id,
            SessionRef = device.Session,
            HostVerified = query.Kind != LiveHostProbeKind.UnverifiedHost &&
                query.Kind != LiveHostProbeKind.Unreachable &&
                query.Kind != LiveHostProbeKind.ProtocolError,
            AuthRequired = query.Kind == LiveHostProbeKind.AuthRequired,
            Diagnostic = query.Error,
            CheckedUtc = DateTime.UtcNow
        };

        switch (query.Kind)
        {
            case LiveHostProbeKind.LegacyHost:
                state.Engine = "legacy-host";
                break;
            case LiveHostProbeKind.LegacyConfigDisabled:
                state.Engine = "legacy-config";
                state.Diagnostic = "主串流未开启 live_audio_source_switch（传统通道）。";
                break;
            case LiveHostProbeKind.AuthRequired:
                state.Engine = "auth-required";
                break;
            case LiveHostProbeKind.UnverifiedHost:
                state.Engine = "unverified-host";
                break;
            case LiveHostProbeKind.Forbidden:
                state.Engine = "forbidden";
                break;
            case LiveHostProbeKind.Unreachable:
                state.Engine = "unreachable";
                break;
            case LiveHostProbeKind.ProtocolError:
                state.Engine = "protocol-error";
                break;
            case LiveHostProbeKind.Ok:
                var bound = LiveAudioHostClient.BindSession(
                    query.Sessions, device.Id, device.Name,
                    device.ReconnectTarget != null ? device.ReconnectTarget.Address : null);
                switch (bound.Outcome)
                {
                    case SessionBindOutcome.Bound:
                        state.Engine = "live";
                        state.SessionId = bound.Session.SessionId;
                        state.Mode = string.IsNullOrEmpty(bound.Session.Mode) ? "both" : bound.Session.Mode;
                        state.ActiveMode = bound.Session.ActiveMode;
                        state.ActiveSink = bound.Session.ActiveSink;
                        state.SwitchGeneration = bound.Session.SwitchGeneration;
                        state.Diagnostic = null;
                        break;
                    case SessionBindOutcome.LegacySession:
                        state.Engine = "legacy-session";
                        state.SessionId = bound.Session.SessionId;
                        state.Diagnostic = bound.Diagnostic;
                        break;
                    case SessionBindOutcome.Ambiguous:
                        state.Engine = "session-ambiguous";
                        state.Diagnostic = bound.Diagnostic;
                        break;
                    case SessionBindOutcome.AudioInactive:
                        state.Engine = "audio-inactive";
                        state.SessionId = bound.Session.SessionId;
                        state.Diagnostic = bound.Diagnostic;
                        break;
                    default:
                        state.Engine = "session-not-found";
                        state.Diagnostic = bound.Diagnostic;
                        break;
                }
                break;
        }

        if (state.Engine == "live" && device.Session != null)
            knownLiveSessions.GetValue(device.Session, key => new object());
        Interlocked.CompareExchange(ref liveSlotStates[idx], state, cached);
        return state;
    }

    private string ReadDisplayForSlot(int slot, string secondaryDisplay)
    {
        return slot == 1 ? ReadPrimaryDisplay(secondaryDisplay) : secondaryDisplay;
    }

    private bool IsIndependentExtendedDisplay(int slot, string display)
    {
        if (string.IsNullOrEmpty(display)) return false;
        var main = Screen.PrimaryScreen;
        Rectangle bounds = ScreenArrangement.Read(display);
        if (main == null || bounds.IsEmpty || main.Bounds.IntersectsWith(bounds) ||
            !ScreenArrangement.MovableDisplays().Contains(display))
            return false;
        Rectangle capture = ReadStreamCapture(slot);
        return capture.IsEmpty || capture == bounds;
    }

    private bool LiveAudioFollowActive(int slot, string display)
    {
        if (slot != 1 && slot != 2) return false;
        var device = owner.GetDeviceState(slot);
        if (!device.Available || !audioFollow.AppliesTo(device.Id) || device.Audio != true ||
            !HasActiveStreamTransport(slot))
            return false;
        var live = liveSlotStates[slot - 1];
        string expectedEndpoint = audioFollow.LiveFollowEndpoint;
        if (live == null || live.Engine != "live" || !ReferenceEquals(live.SessionRef, device.Session) ||
            !string.Equals(live.DeviceId, device.Id, StringComparison.OrdinalIgnoreCase) ||
            live.Mode != "follow" || expectedEndpoint == null ||
            !string.Equals(live.ActiveSink, expectedEndpoint, StringComparison.OrdinalIgnoreCase))
            return false;
        return IsIndependentExtendedDisplay(slot, display);
    }

    private T ReadFollow<T>(Func<AudioFollowDisplay, T> read)
    {
        lock (audioFollowLock) return read(audioFollow);
    }

    private void UpdateAudioFollow()
    {
        lock (audioFollowLock)
        {
            if (closing || !audioFollow.NeedsUpdate) return;
            string secondaryDisplay = ReadSecondaryDisplay();
            if (audioFollow.IsLiveSwitch)
            {
                int slot = audioFollow.FollowSlot;
                string display = ReadDisplayForSlot(slot, secondaryDisplay);
                string endpoint = audioFollow.LiveFollowEndpoint;
                audioFollow.Update(display, endpoint, LiveAudioFollowActive(slot, display));
                return;
            }
            string bound = ReadAudioBinding();
            audioFollow.Update(secondaryDisplay, bound, AudioFollowActive(bound, secondaryDisplay));
        }
    }

    internal static int AudioWindowDelay(uint kind)
    {
        return kind == 0x000b ? 30 : 150;
    }

    internal sealed class AudioRefreshScheduler : IDisposable
    {
        private readonly object gate = new object();
        private readonly Action refresh;
        private readonly System.Threading.Timer timer;
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private long due = -1;
        private bool fast, running, pending, disposed;

        internal AudioRefreshScheduler(Action refresh)
        {
            this.refresh = refresh;
            timer = new System.Threading.Timer(Run, null, Timeout.Infinite, Timeout.Infinite);
        }

        internal void Schedule(int delay)
        {
            lock (gate)
            {
                if (disposed) return;
                if (running)
                {
                    if (delay != 0) pending = true;
                    return;
                }
                // A periodic refresh or subsequent location event should not postpone a queued drop.
                if (due >= 0 && (delay == 0 || fast && delay == 150)) return;
                fast = delay != 150;
                due = clock.ElapsedMilliseconds + delay;
                timer.Change(delay, Timeout.Infinite);
            }
        }

        private void Run(object ignored)
        {
            lock (gate)
            {
                if (disposed || running || due < 0) return;
                long remaining = due - clock.ElapsedMilliseconds;
                if (remaining > 0)
                {
                    timer.Change((int)remaining, Timeout.Infinite);
                    return;
                }
                due = -1;
                running = true;
            }
            while (true)
            {
                try { refresh(); }
                catch (Exception ex) { Trace.TraceWarning(ex.Message); }
                lock (gate)
                {
                    if (disposed || !pending)
                    {
                        running = false;
                        return;
                    }
                    pending = false;
                }
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                disposed = true;
                timer.Dispose();
            }
        }
    }

    internal sealed class IdleDisplayRetry
    {
        private DateTime eligibleAt;
        private int failures;

        internal void Reset()
        {
            eligibleAt = DateTime.MinValue;
            failures = 0;
        }

        internal bool IsDue(DateTime now)
        {
            if (eligibleAt == DateTime.MinValue) eligibleAt = now.AddSeconds(8);
            return now >= eligibleAt;
        }

        internal void Complete(DateTime now, bool success)
        {
            failures = success ? 0 : Math.Min(5, failures + 1);
            eligibleAt = now.AddSeconds(success ? 8 : Math.Min(300, 30 << (failures - 1)));
        }
    }

    private void OnPowerModeChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs args)
    {
        if (closing) return;
        if (args.Mode == Microsoft.Win32.PowerModes.Suspend)
        {
            lock (displayLifecycle)
            {
                topologySuspended = true;
                DisplayPaths.Invalidate();
                lastActivePrimaryTarget = lastActiveSecondaryTarget = null;
                try
                {
                    var layout = DisplayPaths.ReadDesktopLayout();
                    for (int slot = 1; slot <= 2; slot++)
                        RememberIndependentTarget(slot, layout);
                }
                catch (System.ComponentModel.Win32Exception ex) { Trace.TraceWarning(ex.Message); }
            }
        }
        if (args.Mode == Microsoft.Win32.PowerModes.Resume)
        {
            DisplayPaths.Invalidate();
            ProtectPreparedDisplays();
            topologySuspended = false;
            topologyRecovery.Schedule(true);
        }
    }

    private void OnDisplaySettingsChanged(object sender, EventArgs args)
    {
        DisplayPaths.Invalidate();
        if (!closing && !topologySuspended) topologyRecovery.Schedule(false);
    }

    private void RefreshAfterTopology(bool resumed)
    {
        if (closing || topologySuspended || !IsManagedDisplay()) return;
        try
        {
            lock (displayLifecycle)
            {
                if (closing) return;
                string revision = DisplayPaths.ReadDesktopLayout().Revision;
                if (CanSkipTopologyRecovery(resumed, revision, recoveredTopology, driverRecovery)) return;
                if (resumed && !audioTransition && !idleCleanupActive &&
                    !DisplayPaths.HasClonedVirtualOutput(true, null, null))
                {
                    RestoreMissingTarget(1, true, lastActivePrimaryTarget, lastActiveSecondaryTarget);
                    RestoreMissingTarget(2, true, lastActiveSecondaryTarget, lastActivePrimaryTarget);
                }
                CheckDriverRecovery(DisplayPaths.ReadDesktopLayout());
                recoveredTopology = DisplayPaths.ReadDesktopLayout().Revision;
                for (int slot = 0; slot < 2; slot++) liveSlotStates[slot] = null;
                AudioFollowDisplay.InvalidateEndpointCache();
            }
            // The product service supervises its own child and retries across session changes.
            // Keep the network check and the audio refresh off the display lock.
            bool ready = ReadHostInfo(1) != null;
            NearbyDevices.LogReconnect(ready ? "topology recovery: host online" : "topology recovery: host pending");
            audioWindowRefresh.Schedule(0);
            if (!ready && resumed && !closing) recoveredTopology = null;
            CheckIdleDisplays(null);
        }
        catch (Exception) { NearbyDevices.LogReconnect("topology recovery: failed"); }
    }

    private bool RunMttAdapterTask(bool enable)
    {
        if (mttTasksUnbound) return false;
#if PANEL_HTTP_CHECKS
        if (MttAdapterTaskFixture != null)
            return MttAdapterTaskFixture(enable);
#endif
        try
        {
            string taskName = enable ? "TabletDisplay-SecondDisplay-Enable" : "TabletDisplay-SecondDisplay-Disable";
            var start = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "schtasks.exe"),
                Arguments = "/Run /TN \"" + taskName + "\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using (var process = Process.Start(start))
            {
                if (process == null) return false;
                if (!process.WaitForExit(5000)) return false;
                if (process.ExitCode != 0) return false;
            }
            int attempts = enable ? 28 : 16;
            for (int i = 0; i < attempts; i++)
            {
                DisplayPaths.InvalidateAvailableCache();
                if (IsBoundMttAvailable() == enable) return true;
                Thread.Sleep(250);
            }
            DisplayPaths.InvalidateAvailableCache();
            return IsBoundMttAvailable() == enable;
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("MttVDD adapter task (" + (enable ? "enable" : "disable") + ") failed: " + ex.Message);
            return false;
        }
    }

    private void EnsureMttAdapterEnabled()
    {
        if (!IsManagedDisplay()) return;
        DisplayPaths.InvalidateAvailableCache();
        if (IsBoundMttAvailable()) return;
        RunMttAdapterTask(true);
    }

    private bool IsBoundMttAvailable()
    {
        string target = primaryTarget;
        return target == null ? DisplayPaths.AvailableMttCount() > 0 :
            DisplayPaths.AvailableTargets(new[] { target }).Contains(target);
    }

    private void DisableMttAdapterIfIdle()
    {
#if PANEL_HTTP_CHECKS
        if (MttAdapterTaskFixture != null)
        {
            RunMttAdapterTask(false);
            return;
        }
#endif
        if (!IsManagedDisplay()) return;
        try
        {
            var layout = DisplayPaths.ReadDesktopLayout();
            if (layout.Targets.Any(target => target.Mtt)) return;
            DisplayPaths.InvalidateAvailableCache();
            if (!IsBoundMttAvailable()) return;
            RunMttAdapterTask(false);
        }
        catch (Exception ex) { Trace.TraceWarning(ex.Message); }
    }

    private void RestoreMissingTarget(int slot, bool resumed, string target, string excluded)
    {
        if (target == null || string.Equals(target, excluded, StringComparison.OrdinalIgnoreCase)) return;
        if (ShouldRestoreTarget(resumed, IsSlotOccupied(slot), true, DisplayPaths.ActiveVirtualDisplay(target) == null))
        {
            EnsureMttAdapterEnabled();
            DisplayPaths.EnableVirtual(true, target, excluded);
        }
    }

    internal static bool CanSkipTopologyRecovery(bool resumed, string revision, string previous,
        TargetRecovery[] recoveries)
    {
        return !resumed && revision == previous && !recoveries.Any(recovery => recovery.Waiting);
    }

    internal sealed class TargetRecovery
    {
        internal string Target { get; private set; }
        private bool wasUnavailable;
        internal bool Waiting { get { return wasUnavailable; } }

        internal void Remember(string target)
        {
            Target = target;
            wasUnavailable = false;
        }

        internal bool ObserveAvailability(bool available)
        {
            if (Target == null) return false;
            if (!available)
            {
                wasUnavailable = true;
                return false;
            }
            bool restore = wasUnavailable;
            Remember(null);
            return restore;
        }
    }

    private void CheckDriverRecovery(DisplayPaths.DesktopLayout layout)
    {
        if (idleCleanupActive || audioTransition) return;
        var candidates = new string[2];
        for (int slot = 1; slot <= 2; slot++)
        {
            var recovery = driverRecovery[slot - 1];
            string target = ReadSlotTarget(slot);
            if (!IsSlotOccupied(slot) || !string.Equals(target, recovery.Target, StringComparison.OrdinalIgnoreCase))
            {
                recovery.Remember(null);
                continue;
            }
            var active = layout.FindTarget(target);
            if (active == null) candidates[slot - 1] = target;
            else if (active.PrimarySource || active.CloneGroup != null) recovery.Remember(null);
        }
        if (candidates.All(target => target == null)) return;
        var available = DisplayPaths.AvailableTargets(candidates);
        for (int slot = 1; slot <= 2; slot++)
        {
            string target = candidates[slot - 1];
            if (target != null && driverRecovery[slot - 1].ObserveAvailability(available.Contains(target)) &&
                !DisplayPaths.HasClonedVirtualOutput(true, null, null))
            {
                EnsureMttAdapterEnabled();
                DisplayPaths.EnableVirtual(true, target, ReadSlotTarget(3 - slot));
            }
        }
    }

    private void RememberIndependentTarget(int slot, DisplayPaths.DesktopLayout layout)
    {
        string id = ReadSlotTarget(slot);
        var target = layout.FindTarget(id);
        string value = target != null && !target.PrimarySource && target.CloneGroup == null && IsSlotOccupied(slot)
            ? id : null;
        if (slot == 1) lastActivePrimaryTarget = value;
        else lastActiveSecondaryTarget = value;
    }

    internal sealed class TopologyRecovery : IDisposable
    {
        private readonly object gate = new object();
        private readonly System.Threading.Timer timer;
        private readonly Action<bool> action;
        private readonly int delay;
        private long deadline;
        private bool resume, disposed, working, scheduled;

        internal TopologyRecovery(int delay, Action<bool> action)
        {
            this.delay = delay;
            this.action = action;
            timer = new System.Threading.Timer(Dispatch, null, Timeout.Infinite, Timeout.Infinite);
        }

        internal void Schedule(bool isResume)
        {
            lock (gate)
            {
                if (disposed) return;
                resume |= isResume;
                scheduled = true;
                deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * delay / 1000;
                timer.Change(delay, Timeout.Infinite);
            }
        }

        private void Dispatch(object ignored)
        {
            bool wasResume;
            lock (gate)
            {
                if (disposed || working || !scheduled) return;
                long remaining = deadline - Stopwatch.GetTimestamp();
                if (remaining > 0)
                {
                    timer.Change(Math.Max(1, (int)(remaining * 1000 / Stopwatch.Frequency)), Timeout.Infinite);
                    return;
                }
                working = true;
                scheduled = false;
                wasResume = resume;
                resume = false;
            }
            try { action(wasResume); }
            finally
            {
                lock (gate)
                {
                    working = false;
                    if (!disposed && scheduled) timer.Change(delay, Timeout.Infinite);
                }
            }
        }

        public void Dispose()
        {
            lock (gate) { disposed = true; timer.Dispose(); }
        }
    }

    private void ProtectPreparedDisplays()
    {
        Interlocked.Exchange(ref displayPreparationUntil, Stopwatch.GetTimestamp() + 15 * Stopwatch.Frequency);
    }

    private bool DisplayPreparationProtected()
    {
        return topologySuspended || audioTransition || panelAge != null && panelAge.ElapsedMilliseconds < 8000 ||
            Stopwatch.GetTimestamp() < Interlocked.Read(ref displayPreparationUntil);
    }

    private static string RetainedTarget()
    {
        var secondary = ReadSecondaryRuntime();
        return secondary != null && secondary.retainDisplay ? secondary.target : null;
    }

    private bool OrphanCleanupProtected(bool exiting)
    {
        if (exiting) return false;
        return closing || DisplayPreparationProtected() || HasStreamForUpdate();
    }

    private object DescribeOrphanedDisplays()
    {
        try
        {
            var layout = DisplayPaths.ReadDesktopLayout();
            bool occupied = HasStreamForUpdate();
            string retained = RetainedTarget();
            var orphans = DisplayPaths.FindOrphanedTargets(layout, occupied, retained);
            var removable = DisplayPaths.RemovableOrphanedTargets(layout, occupied, retained);
            return new {
                count = orphans.Length,
                canClean = removable.Length > 0 && !DisplayPreparationProtected(),
                displays = orphans.Select(target => target.SourceName).Where(name => !string.IsNullOrEmpty(name))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            };
        }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    private object DescribeOrphanedDisplayDiagnostics(DisplayPaths.DesktopLayout layout)
    {
        return DiagnosticReport.DescribeOrphanedDisplays(layout, HasStreamForUpdate(), RetainedTarget(),
            DisplayPreparationProtected());
    }

    private string ReadRetainedTarget()
    {
#if PANEL_HTTP_CHECKS
        if (RetainedTargetFixture != null) return RetainedTargetFixture();
#endif
        return RetainedTarget();
    }

    private int InvokeRemoveOrphanedTargets(string retainedTarget, Func<bool> isProtected,
        Func<DisplayPaths.DesktopLayout, DisplayPaths.DesktopTarget[], Action> prepareWindowRecovery, string expectedRevision)
    {
#if PANEL_HTTP_CHECKS
        if (RemoveOrphanedTargetsFixture != null)
            return RemoveOrphanedTargetsFixture(retainedTarget, isProtected, prepareWindowRecovery, expectedRevision);
#endif
        return DisplayPaths.RemoveOrphanedTargets(retainedTarget, isProtected, prepareWindowRecovery, expectedRevision);
    }

    private int CleanOrphanedDisplays(bool exiting, string expectedRevision = null)
    {
        if (!Monitor.TryEnter(connectLifecycle)) return -1;
        try
        {
            lock (displayLifecycle)
            {
                if ((!exiting && idleCleanupActive) || OrphanCleanupProtected(exiting)) return -1;
                string retained = exiting ? null : ReadRetainedTarget();
                return InvokeRemoveOrphanedTargets(retained,
                    () => OrphanCleanupProtected(exiting), ScreenArrangement.PrepareWindowRecovery, expectedRevision);
            }
        }
        finally { Monitor.Exit(connectLifecycle); }
    }

    private void QueueOrphanCleanup()
    {
        if (idleCleanupQueued || idleCleanupActive) return;
        var layout = DisplayPaths.ReadDesktopLayout();
        if (orphanCleanupRevision != layout.Revision)
        {
            orphanCleanupRevision = layout.Revision;
            orphanCleanupRetry.Reset();
        }
        if (OrphanCleanupProtected(false) ||
            DisplayPaths.RemovableOrphanedTargets(layout, false, RetainedTarget()).Length == 0)
        {
            orphanCleanupRetry.Reset();
            return;
        }
        if (!orphanCleanupRetry.IsDue(DateTime.UtcNow)) return;
        idleCleanupQueued = true;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            int removed = 0;
            try { removed = CleanOrphanedDisplays(false, layout.Revision); }
            catch (Exception ex) { Trace.TraceWarning(ex.Message); }
            finally
            {
                lock (displayLifecycle)
                {
                    orphanCleanupRetry.Complete(DateTime.UtcNow, removed > 0);
                    idleCleanupQueued = false;
                }
            }
        });
    }

    private void CheckIdleDisplays(object ignored)
    {
        if (!Monitor.TryEnter(displayLifecycle)) return;
        try
        {
            string second = ReadSecondaryDisplay();
            if (closing) return;
            int liveSlot = ReadFollow(settings => settings.IsLiveSwitch ? settings.FollowSlot : 0);
            if (liveSlot == 1 || liveSlot == 2)
            {
                var liveDevice = owner.GetDeviceState(liveSlot);
                if (!liveDevice.Available || !ReadFollow(settings => settings.AppliesTo(liveDevice.Id)))
                {
                    liveSlotStates[liveSlot - 1] = null;
                }
                else
                {
                    var currentLive = liveSlotStates[liveSlot - 1];
                    if (currentLive == null || DateTime.UtcNow - currentLive.CheckedUtc >= TimeSpan.FromSeconds(3))
                    {
                        // Refresh asynchronously so displayLifecycle is never held across HTTPS I/O.
                        var snapshot = liveDevice;
                        ThreadPool.QueueUserWorkItem(_ => {
                            if (!closing) ProbeSlotLiveAudio(liveSlot, snapshot, true);
                        });
                    }
                }
            }
            bool managed = IsManagedDisplay();
            QueueOrphanCleanup();
            for (int slot = 1; slot <= 2; slot++)
            {
                var device = owner.GetDeviceState(slot);
                if (device.Available)
                {
                    bool ordinary = slot != 2 || ReadAudioBinding() == null;
                    nearby.OnConnected(slot, device.Id, ordinary);
                    int recoverySlot;
                    if (ordinary && ordinaryRecoverySlots.TryGetValue(device.Id, out recoverySlot) && recoverySlot == slot)
                        ordinaryRecoverySlots.Remove(device.Id);
                    if (!ordinary && !ReadFollow(settings => settings.AppliesTo(device.Id)) && ordinaryRecoverySlots.ContainsKey(device.Id))
                        owner.Disconnect(slot, device.Id, device.Session);
                    bool savedAudio;
                    if (pendingAudioRestore.TryGetValue(device.Id, out savedAudio))
                    {
                        if (device.SavedAudio == savedAudio) pendingAudioRestore.Remove(device.Id);
                        else owner.SetAudioMode(slot, savedAudio, device.Session);
                    }
                }
                if (managed && !topologySuspended)
                {
                    string ownedTarget = ReadSlotTarget(slot);
                    var active = DisplayPaths.ReadDesktopLayout().FindTarget(ownedTarget);
                    if (!device.Available && !device.Legacy) driverRecovery[slot - 1].Remember(null);
                    else if (active != null)
                        driverRecovery[slot - 1].Remember(active.PrimarySource || active.CloneGroup != null ? null : ownedTarget);
                }
                string slotDisplay = slot == 1 ? ReadPrimaryDisplay(second) : second;
                CheckCaptureRecovery(slot, device, slotDisplay);
                var retry = idleDisplayRetries[slot - 1];
                if (!CanCleanIdleDisplay(slot, second, managed))
                {
                    retry.Reset();
                    continue;
                }
                if (!idleCleanupQueued && retry.IsDue(DateTime.UtcNow))
                {
                    int candidate = slot;
                    idleCleanupQueued = true;
                    ThreadPool.QueueUserWorkItem(_ => CleanIdleDisplay(candidate));
                }
            }
        }
        catch (Exception ex) { Trace.TraceWarning(ex.Message); }
        finally { Monitor.Exit(displayLifecycle); }
    }

    private bool CanCleanIdleDisplay(int slot, string second, bool managed)
    {
        if (OrphanCleanupProtected(false)) return false;
        return slot == 2 && RetainedTarget() == null &&
            File.Exists(Path.Combine(SecondaryRuntimeDirectory, "runtime.json"));
    }

    private void CleanIdleDisplay(int slot)
    {
        bool attempted = false, success = false, managed = false;
        try
        {
            // Connection operations take connectLifecycle before displayLifecycle. Reserve the
            // topology only after confirming no such operation has passed its preparation gate.
            if (!Monitor.TryEnter(connectLifecycle)) return;
            try
            {
                lock (displayLifecycle)
                {
                    string second = ReadSecondaryDisplay();
                    managed = IsManagedDisplay();
                    if (!CanCleanIdleDisplay(slot, second, managed)) return;
                    idleCleanupActive = true;
                    if (slot == 1) lastActivePrimaryTarget = null;
                    else lastActiveSecondaryTarget = null;
                    attempted = true;
                }
            }
            finally { Monitor.Exit(connectLifecycle); }

            var result = ExecuteDisplayScript("Start-SecondDisplay.ps1", "-Stop -IfIdle -KeepDisplay");
            success = result.status;
            if (!success) Trace.TraceWarning(result.error);
        }
        catch (Exception ex) { Trace.TraceWarning(ex.Message); }
        finally
        {
            lock (displayLifecycle)
            {
                idleCleanupActive = false;
                idleCleanupQueued = false;
                var retry = idleDisplayRetries[slot - 1];
                if (closing || audioTransition || nearby.HasPendingConnection(slot) || IsSlotOccupied(slot))
                    retry.Reset();
                else if (attempted)
                {
                    retry.Complete(DateTime.UtcNow, success);
                    if (success)
                    {
                        DisplayPaths.Invalidate();
                        if (slot == 1 && !managed) primaryTarget = null;
                    }
                }
            }
        }
    }

    private void RequireDisplayPreparationAvailable()
    {
        if (idleCleanupActive)
            throw new InvalidOperationException("正在释放空闲副屏，请稍后重试连接或切换。");
    }

    private sealed class CaptureRecovery
    {
        public string DeviceId, Display, Target;
        public volatile string Status;
        public Rectangle Bounds;
        public DateTime NextAttempt;
        public int Attempts, Rebuilds;
        public string Revision;
        public object Session;
        public bool Pending;
    }

    private void CheckCaptureRecovery(int slot, CameraPreview.DeviceState device, string display)
    {
        var recovery = recoveries[slot - 1];
        var topology = DisplayPaths.ReadDesktopLayout();
        var target = topology.FindTarget(ReadSlotTarget(slot));
        var source = topology.Sources.FirstOrDefault(candidate => candidate.Name == display);
        Rectangle bounds = source == null ? Rectangle.Empty : new Rectangle(source.X, source.Y, source.Width, source.Height);
        string status = !device.Available && !device.Legacy ? null :
            target == null ? "target-missing" : target.CloneGroup != null || target.PrimarySource ? "target-shared" :
            source == null || target.SourceName != display ? "source-mismatch" : null;
        Rectangle capture = ReadStreamCapture(slot);
        bool mismatch = status == null && target != null && !capture.IsEmpty && capture != bounds;
        if (mismatch) status = "capture-mismatch";
        if (recovery.Status != status && status != null)
            NearbyDevices.LogReconnect("capture binding: " + status);
        recovery.Status = status;
        if (!mismatch || !device.CanSelectDisplay || string.IsNullOrEmpty(device.Id))
        {
            recovery.DeviceId = null;
            return;
        }
        DateTime now = DateTime.UtcNow;
        if (recovery.DeviceId != device.Id || recovery.Target != target.Key ||
            recovery.Display != display || recovery.Bounds != bounds || recovery.Revision != topology.Revision ||
            recovery.Session != device.Session)
        {
            recovery.DeviceId = device.Id;
            recovery.Display = display;
            recovery.Target = target.Key;
            recovery.Bounds = bounds;
            recovery.Revision = topology.Revision;
            recovery.Session = device.Session;
            recovery.NextAttempt = now.AddSeconds(1);
            recovery.Attempts = 0;
        }
        if (recovery.Pending || recovery.Attempts >= 2 || now < recovery.NextAttempt) return;
        recovery.Pending = true;
        recovery.Attempts++;
        recovery.NextAttempt = now.AddSeconds(5);
        string expectedTarget = target.Key;
        QueueCaptureProbe(displayLifecycle, () => FindCaptureIndex(display, topology), index => {
            recovery.Pending = false;
            if (closing || topologySuspended || index < 0) return;
            var current = owner.GetDeviceState(slot);
            // Refresh even if the notification has not arrived yet.
            var currentLayout = DisplayPaths.ReadDesktopLayout(true);
            var currentTarget = currentLayout.FindTarget(ReadSlotTarget(slot));
            if (CanCommitCapture(topology.Generation, currentLayout.Generation, expectedTarget, display,
                currentTarget) && current.Session == device.Session && current.Id == device.Id &&
                recovery.Status == "capture-mismatch" && recovery.DeviceId == device.Id &&
                owner.SelectDisplay(slot, device.Id, index, device.Session))
                recovery.Rebuilds++;
        });
    }

    internal static void QueueCaptureProbe(object lifecycle, Func<int> probe, Action<int> commit)
    {
        ThreadPool.QueueUserWorkItem(_ => {
            int index = -1;
            try { index = probe(); }
            catch (Exception ex) { Trace.TraceWarning(ex.Message); }
            try { lock (lifecycle) commit(index); }
            catch (Exception ex) { Trace.TraceWarning(ex.Message); }
        });
    }

    internal static bool CanCommitCapture(long generation, long currentGeneration, string target, string source,
        DisplayPaths.DesktopTarget actual)
    {
        return generation == currentGeneration && actual != null && actual.Key == target &&
            actual.SourceName == source && actual.CloneGroup == null && !actual.PrimarySource;
    }

    private static int FindCaptureIndex(string display, DisplayPaths.DesktopLayout topology)
    {
        string root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "live-audio-host");
        string program = Path.Combine(root, "tools", "dxgi-info.exe");
        if (!File.Exists(program)) return -1;
        using (var probe = Process.Start(new ProcessStartInfo(program) {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            StandardOutputEncoding = new UTF8Encoding(false)
        }))
        {
            var output = probe.StandardOutput.ReadToEndAsync();
            if (!probe.WaitForExit(2000))
            {
                probe.Kill();
                return -1;
            }
            if (probe.ExitCode != 0 || !output.Wait(500)) return -1;
            var names = Regex.Matches(output.Result, @"Output Name\s*:\s*(\S+)\s+AttachedToDesktop\s*:\s*yes")
                .Cast<Match>().Select(match => match.Groups[1].Value).ToArray();
            // Only use the enumeration if all current desktop sources are present exactly once.
            var expected = new HashSet<string>(topology.Sources.Select(source => source.Name), StringComparer.OrdinalIgnoreCase);
            if (names.Length != expected.Count || !expected.SetEquals(names)) return -1;
            int index = Array.FindIndex(names, name => string.Equals(name, display, StringComparison.OrdinalIgnoreCase));
            return index <= 12 ? index : -1;
        }
    }

    // Observe the specific peer without logging its address or HTTP contents.
    private int ObserveReconnectTcp(int slot, NearbyDevices.Device device)
    {
        int port = slot == 1 ? primaryBasePort : secondaryBasePort;
        try
        {
            var peers = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections()
                .Where(connection => connection.RemoteEndPoint.Address.Equals(device.Address));
            int stage = 0;
            foreach (var connection in peers)
            {
                int localPort = connection.LocalEndPoint.Port;
                if (localPort == port + 21) return 3;
                if (localPort == port - 5) stage = 2;
                if (localPort == port && stage == 0) stage = 1;
            }
            return stage;
        }
        catch (NetworkInformationException) { return 0; }
    }

    private object ChangeAudioMode(int slot, string id, string mode, AudioTiming timing)
    {
        Guid deviceId;
        if (!Guid.TryParseExact(id, "D", out deviceId))
            throw new InvalidOperationException("设备身份无效，请刷新设备状态。");
        long phaseStart = Stopwatch.GetTimestamp();
        lock (connectLifecycle)
        {
            if (timing != null) timing.Add("connectLock", phaseStart);
            bool reconnect, previousFollow, primaryIdentity, borrowedPrimary;
            string boundTarget, boundToken;
            int pairedSlot, ordinarySlot;
            CameraPreview.DeviceState device;
            bool legacyCaptureBound;
            phaseStart = Stopwatch.GetTimestamp();
            lock (displayLifecycle)
            {
                if (timing != null) timing.Add("initialDisplayLock", phaseStart);
                device = owner.GetDeviceState(slot);
                if (!device.Available || device.Id != id || !device.SavedAudio.HasValue)
                    throw new InvalidOperationException("设备连接已变化，请重试。");
                bool previousAudio;
                if (pendingAudioRestore.TryGetValue(id, out previousAudio) && device.SavedAudio != previousAudio)
                    throw new InvalidOperationException("正在恢复设备之前的声音设置，请稍等。");
                pendingAudioRestore.Remove(id);
                legacyCaptureBound = slot == 2 && ReadAudioBinding() != null;
            }

            if (!legacyCaptureBound)
            {
                object liveResult;
                if (TryChangeLiveAudioMode(slot, id, mode, device, out liveResult, timing))
                    return liveResult;
            }

            lock (displayLifecycle)
            {
                device = owner.GetDeviceState(slot);
                if (!device.Available || device.Id != id || !device.SavedAudio.HasValue)
                    throw new InvalidOperationException("设备连接已变化，请重试。");
                string binding = ReadAudioBinding(out primaryIdentity, out borrowedPrimary, out boundTarget, out boundToken);
                previousFollow = ReadFollow(settings => settings.AppliesTo(id)) && slot == 2 && binding != null;
                ordinarySlot = slot == 2 && primaryIdentity ? 1 : slot;
                bool follow = mode == "follow";
                pairedSlot = follow ? 2 : ordinarySlot;
                reconnect = follow ? slot != 2 || binding == null || device.Audio != true :
                    mode == "both" && slot == 2 && binding != null;
                int other = slot == 1 ? 2 : 1;
                if (follow && (IsSlotOccupied(other) || nearby.HasPendingConnection(other) ||
                    ReadFollow(settings => settings.Enabled && !settings.AppliesTo(id))))
                    throw new InvalidOperationException("专用音频通道同一时间只支持一台副屏。");
                if (reconnect) RequireDisplayPreparationAvailable();
                if (reconnect && !device.CanDisconnect)
                    throw new InvalidOperationException("当前安卓客户端不支持自动断开重连，请更新客户端。");
                if (reconnect && device.ReconnectTarget == null)
                    throw new InvalidOperationException("无法从当前控制连接确定重连地址，请从设备列表重新连接。");
                if (reconnect && pairedSlot != slot && (IsSlotOccupied(pairedSlot) || nearby.HasPendingConnection(pairedSlot)))
                    throw new InvalidOperationException("所需串流通道正在使用，请先释放该通道。");
            }

            string identity = null;
            BorrowedDisplaySnapshot borrowed = null;
            bool changedAudio = false, disconnectAttempted = false, disconnectSent = false, preparedCapture = false;
            int connectedSlot = 0;
            lock (displayLifecycle) audioTransition = reconnect;
            try
            {
                if (reconnect) reconnectStage = "核验显示目标和串流服务";
                if (reconnect && mode == "follow" && slot == 1)
                {
                    reconnectStage = "暂存并核验原配对身份";
                    identity = PreparePrimaryAudioIdentity();
                    reconnectStage = IsManagedDisplay() ? "核验原扩展屏目标和专用捕获条件" : "启动并核验专用捕获";
                }
                lock (displayLifecycle)
                {
                    var currentBeforePrepare = owner.GetDeviceState(slot);
                    if (!ReferenceEquals(currentBeforePrepare.Session, device.Session) || currentBeforePrepare.Id != id)
                        throw new InvalidOperationException("准备期间设备连接已变化，请重试。");
                    if (reconnect && mode == "follow")
                    {
                        if (slot == 1 && IsManagedDisplay())
                        {
                            string endpoint = audioFollow.FollowEndpoint;
                            if (endpoint == null)
                                throw new InvalidOperationException("专用播放端点或仅捕获串流组件未就绪，请检查虚拟音频设备。");
                            borrowed = CaptureBorrowedPrimarySnapshot(1, null);
                            ValidateBorrowedPrimaryFollowPreflight(endpoint, identity, borrowed);
                            preparedCapture = false;
                        }
                        else if (slot == 2 && borrowedPrimary)
                        {
                            string endpoint = audioFollow.FollowEndpoint;
                            if (endpoint == null)
                                throw new InvalidOperationException("专用播放端点或仅捕获串流组件未就绪，请检查虚拟音频设备。");
                            borrowed = ValidateBorrowedPrimaryReuse(endpoint, boundTarget);
                            preparedCapture = true;
                        }
                        else
                        {
                            preparedCapture = slot == 1 || previousFollow;
                            PrepareFollowTransition(slot, identity);
                        }
                    }
                    else if (reconnect && pairedSlot == 1)
                    {
                        if (slot == 2 && borrowedPrimary)
                            borrowed = ValidateBorrowedPrimaryReturn(boundTarget);
                        else
                            PrepareSlot(1, null);
                    }
                    else if (reconnect)
                        ValidateSecondaryTransition(null);
                    var currentAfterPrepare = owner.GetDeviceState(slot);
                    if (!ReferenceEquals(currentAfterPrepare.Session, device.Session) || currentAfterPrepare.Id != id)
                        throw new InvalidOperationException("准备期间设备连接已变化，请重试。");
                    lock (audioFollowLock) audioFollow.Configure(id, mode == "follow", ordinarySlot == 1);
                    changedAudio = device.SavedAudio != (mode != "host");
                    if (changedAudio && !owner.SetAudioMode(slot, mode != "host", device.Session))
                        throw new InvalidOperationException("设备未收到声音设置，请重试。");
                    if (reconnect)
                    {
                        reconnectStage = "等待平板保存声音设置";
                        var acknowledgement = Stopwatch.StartNew();
                        while (acknowledgement.ElapsedMilliseconds < 2500)
                        {
                            var current = owner.GetDeviceState(slot);
                            if (!ReferenceEquals(current.Session, device.Session))
                                throw new InvalidOperationException("保存声音设置时设备已断开。");
                            if (current.SavedAudio == (mode != "host")) break;
                            Thread.Sleep(50);
                        }
                        if (owner.GetDeviceState(slot).SavedAudio != (mode != "host"))
                            throw new InvalidOperationException("设备未确认声音设置，已取消重连。");
                        reconnectStage = "等待原串流退出";
                        disconnectAttempted = true;
                        if (!owner.Disconnect(slot, id, device.Session))
                            throw new InvalidOperationException("设备未收到断开指令，请重试。");
                        disconnectSent = true;
                        NearbyDevices.LogReconnect("old stream disconnect requested; mode=" + mode + ", slot=" + slot);
                    }
                }

                if (reconnect)
                {
                    var wait = Stopwatch.StartNew();
                    while (IsSlotOccupied(slot) && wait.ElapsedMilliseconds < 18000)
                        Thread.Sleep(200);
                    if (IsSlotOccupied(slot))
                        throw new InvalidOperationException("原串流尚未断开。");
                    if (pairedSlot == 1)
                    {
                        lock (displayLifecycle)
                        {
                            var stop = ExecuteDisplayScript("Start-SecondDisplay.ps1",
                                borrowed != null ? BuildBorrowedStopArguments(borrowed.Target, boundToken) : "-StopCapture -IfIdle");
                            if (!stop.status) Trace.TraceWarning(stop.error);
                            if (IsSlotOccupied(2))
                                throw new InvalidOperationException("专用串流仍有活动连接。");
                            if (borrowed != null && IsPrimaryTargetBorrowed())
                                throw new InvalidOperationException("专用捕获尚未释放原扩展屏目标。");
                        }
                    }
                    if (borrowed != null)
                    {
                        lock (displayLifecycle) RestoreBorrowedPrimaryDisplay(borrowed);
                    }
                    reconnectStage = "准备目标串流并探测平板首页";
                    NearbyDevices.LogReconnect("old stream released; preparing invited host");
                    connectedSlot = ConnectDevice(deviceId, pairedSlot, device.ReconnectTarget, identity,
                        preparedCapture, pairedSlot == slot && borrowed == null,
                        mode == "follow" && borrowed != null ? borrowed.Target : null);
                    reconnectStage = "平板已回应探测，邀请已发出，等待串流建立";
                    wait.Restart();
                    int tcpStage = 0;
                    bool sawTransport = false, sawControl = false;
                    string lastLoggedStage = reconnectStage;
                    while (wait.ElapsedMilliseconds < 25000)
                    {
                        var connected = owner.GetDeviceState(connectedSlot);
                        sawControl |= connected.Available && connected.Id == id;
                        sawTransport |= HasActiveStreamTransport(connectedSlot);
                        if (!sawTransport && !sawControl)
                            tcpStage = Math.Max(tcpStage, ObserveReconnectTcp(connectedSlot, device.ReconnectTarget));
                        if (sawControl) reconnectStage = "平板控制已连接，核验声音模式";
                        else if (sawTransport) reconnectStage = "已观察到串流传输端口，等待平板控制连接";
                        else if (tcpStage == 3) reconnectStage = "已观察到平板 RTSP 连接，等待串流传输";
                        else if (tcpStage == 2) reconnectStage = "已观察到平板 HTTPS 连接，等待串流握手";
                        else if (tcpStage == 1) reconnectStage = "已观察到平板 HTTP 连接，等待配对验证";
                        if (lastLoggedStage != reconnectStage)
                        {
                            lastLoggedStage = reconnectStage;
                            NearbyDevices.LogReconnect("observed tcp=" + tcpStage + ", transport=" + sawTransport + ", control=" + sawControl);
                        }
                        if (connected.Available && connected.Id == id && connected.Audio == true)
                        {
                            bool currentPrimary, currentBorrowed;
                            string currentTarget, currentToken;
                            string bound = ReadAudioBinding(out currentPrimary, out currentBorrowed, out currentTarget, out currentToken);
                            bool targetOk = mode != "follow" || borrowed == null ||
                                (currentBorrowed && string.Equals(currentTarget, borrowed.Target, StringComparison.OrdinalIgnoreCase));
                            if (mode == "follow" ? bound != null && targetOk && AudioCaptureReady(bound) : connectedSlot != 2 || bound == null)
                            {
                                NearbyDevices.LogReconnect("requested stream and audio ready; mode=" + mode);
                                lock (displayLifecycle) ordinaryRecoverySlots.Remove(id);
                                return DescribeAudioMode();
                            }
                        }
                        Thread.Sleep(200);
                    }
                    NearbyDevices.LogReconnect("stream/audio readiness timed out; slot=" + connectedSlot);
                    throw new InvalidOperationException(reconnectStage + "超时。");
                }
                return DescribeAudioMode();
            }
            catch (Exception error)
            {
                string recovery = "";
                string cleanup = "";
                int recoverySlot = slot == 2 && primaryIdentity && !previousFollow ? 1 : slot;
                try
                {
                    lock (displayLifecycle)
                    {
                        bool originalLive = ReferenceEquals(owner.GetDeviceState(slot).Session, device.Session);
                        if (previousFollow && originalLive)
                        {
                            if (!ReadFollow(settings => settings.AppliesTo(id))) lock (audioFollowLock) audioFollow.Configure(id, true, primaryIdentity);
                        }
                        else lock (audioFollowLock) audioFollow.CancelFollow(id);
                        if (changedAudio)
                        {
                            pendingAudioRestore[id] = device.SavedAudio.Value;
                            if (originalLive) owner.SetAudioMode(slot, device.SavedAudio.Value, device.Session);
                        }
                        if (disconnectAttempted)
                        {
                            nearby.ReleaseConnection(pairedSlot, deviceId);
                            if (!originalLive) ordinaryRecoverySlots[id] = ordinarySlot;
                            var replacement = owner.GetDeviceState(pairedSlot);
                            if (replacement.Available && replacement.Id == id &&
                                !ReferenceEquals(replacement.Session, device.Session))
                                owner.Disconnect(pairedSlot, id, replacement.Session);
                        }
                    }
                    var wait = Stopwatch.StartNew();
                    while (((disconnectSent && IsSlotOccupied(slot)) ||
                        (connectedSlot != 0 && IsSlotOccupied(connectedSlot))) && wait.ElapsedMilliseconds < 18000)
                        Thread.Sleep(200);
                    lock (displayLifecycle)
                    {
                        if ((!previousFollow && (preparedCapture || disconnectAttempted)) &&
                            !IsSlotOccupied(2))
                        {
                            string stopArgs = borrowed != null
                                ? BuildBorrowedStopArguments(borrowed.Target, identity ?? boundToken)
                                : slot == 2 ? "-StopCapture -IfIdle -KeepDisplay" : "-StopCapture -IfIdle";
                            var stop = ExecuteDisplayScript("Start-SecondDisplay.ps1", stopArgs);
                            if (!stop.status)
                                cleanup = "。专用捕获清理待重试：" + (stop.error ?? "请稍候");
                        }
                        if (disconnectAttempted && borrowed != null && !IsSlotOccupied(slot))
                            TryRestoreBorrowedPrimaryDisplay(borrowed);
                    }
                    if (disconnectAttempted && !IsSlotOccupied(slot) && !IsSlotOccupied(recoverySlot))
                    {
                        lock (displayLifecycle) ordinaryRecoverySlots[id] = ordinarySlot;
                        if (previousFollow)
                            lock (displayLifecycle) lock (audioFollowLock) audioFollow.Configure(id, true, primaryIdentity);
                        reconnectStage = "恢复原配对连接";
                        bool restored = false;
                        try
                        {
                            string recoveryBorrowed = previousFollow && borrowed != null ? borrowed.Target : null;
                            restored = ReconnectOriginalAudio(recoverySlot, deviceId, device, previousFollow, recoveryBorrowed);
                            if (!restored) throw new InvalidOperationException("设备尚未确认恢复原配对连接。");
                            recovery = "。已使用原配对恢复连接";
                        }
                        finally
                        {
                            if (!restored)
                            {
                                nearby.ReleaseConnection(recoverySlot, deviceId);
                                if (previousFollow)
                                    lock (displayLifecycle) lock (audioFollowLock) audioFollow.CancelFollow(id);
                                lock (displayLifecycle)
                                {
                                    if (previousFollow && borrowed != null && !IsSlotOccupied(2) && IsPrimaryTargetBorrowed())
                                        ExecuteDisplayScript("Start-SecondDisplay.ps1", "-StopCapture -IfIdle");
                                }
                            }
                        }
                    }
                }
                catch (Exception rollback) { recovery = "。恢复原连接时出错：" + rollback.Message; }
                if (disconnectAttempted && !owner.GetDeviceState(recoverySlot).Available)
                    recovery += "。请在安卓首页扫描并使用原配对重新连接";
                throw new InvalidOperationException(error.Message.TrimEnd('。') + cleanup + recovery + "。", error);
            }
            finally
            {
                reconnectStage = null;
                lock (displayLifecycle) audioTransition = false;
                DiscardPrimaryAudioIdentity(identity);
                if (owner.MicReturn != null) owner.MicReturn.ValidateActiveRoute();
            }
        }
    }

    private bool ReconnectOriginalAudio(int slot, Guid id, CameraPreview.DeviceState original,
        bool previousFollow, string borrowedTarget = null)
    {
        // The client applies its saved playback preference only when a stream starts.
        for (int attempt = 0; attempt < 2; attempt++)
        {
            bool reuseCapture = previousFollow && ReadAudioBinding() != null;
            int recoveredSlot = ConnectDevice(id, slot, original.ReconnectTarget, null, reuseCapture,
                slot == 2 && borrowedTarget == null, borrowedTarget);
            var wait = Stopwatch.StartNew();
            while (wait.ElapsedMilliseconds < 18000)
            {
                var recovered = owner.GetDeviceState(recoveredSlot);
                if (recovered.Available && recovered.Id == id.ToString("D"))
                {
                    if (recovered.SavedAudio != original.SavedAudio)
                        owner.SetAudioMode(recoveredSlot, original.SavedAudio.Value, recovered.Session);
                    else if (recovered.Audio == original.SavedAudio)
                        return true;
                    else
                    {
                        if (attempt != 0 || !owner.Disconnect(recoveredSlot, recovered.Id, recovered.Session))
                            return false;
                        break;
                    }
                }
                Thread.Sleep(200);
            }
            if (wait.ElapsedMilliseconds >= 18000) return false;
            nearby.ReleaseConnection(recoveredSlot, id);
            wait.Restart();
            while (IsSlotOccupied(recoveredSlot) && wait.ElapsedMilliseconds < 18000)
                Thread.Sleep(200);
            if (IsSlotOccupied(recoveredSlot)) return false;
        }
        return false;
    }

    private static string EncodeDisplayTarget(string target)
    {
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(target));
    }

    private static string BuildBorrowedStopArguments(string target, string identityToken)
    {
        if (!string.IsNullOrEmpty(target) && !string.IsNullOrEmpty(identityToken))
            return "-StopCapture -IfIdle -BorrowedPrimaryTargetBase64 " + EncodeDisplayTarget(target) +
                " -IdentityToken " + identityToken;
        return "-StopCapture -IfIdle";
    }

    private BorrowedDisplaySnapshot CaptureBorrowedPrimarySnapshot(int slot, string expectedTarget)
    {
        if (!IsManagedDisplay())
            throw new InvalidOperationException("当前模式不支持借用主路虚拟屏目标。");
        string target = FindPrimaryTarget();
        if (string.IsNullOrEmpty(target) ||
            (expectedTarget != null && !string.Equals(target, expectedTarget, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("无法确认活动的主路虚拟屏目标。");
        string display = TabletDisplay.DisplayPaths.ActiveVirtualDisplay(target);
        if (string.IsNullOrEmpty(display) ||
            !string.Equals(TabletDisplay.DisplayPaths.VirtualTarget(display, true), target, StringComparison.OrdinalIgnoreCase) ||
            !ScreenArrangement.MovableDisplays().Contains(display) ||
            TabletDisplay.DisplayPaths.HasClonedVirtualOutput(true, target, null))
            throw new InvalidOperationException("原扩展屏当前不是独立扩展显示，无法保持目标切换。");
        int refreshRate;
        Rectangle bounds = ScreenArrangement.Read(display, out refreshRate);
        Rectangle main = ScreenArrangement.Read(Screen.PrimaryScreen.DeviceName);
        if (bounds.IsEmpty || refreshRate <= 0 || main.IsEmpty || bounds.IntersectsWith(main))
            throw new InvalidOperationException("无法读取原扩展屏的分辨率、刷新率或位置。");
        Rectangle capture = ReadStreamCapture(slot);
        if (!capture.IsEmpty && capture != bounds)
            throw new InvalidOperationException("当前副屏尚未处于独立扩展捕获状态，请切回扩展模式后重试。");
        var layout = TabletDisplay.DisplayPaths.ReadDesktopLayout();
        if (!layout.Sources.Any(source => !source.Primary &&
            string.Equals(source.Name, display, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("原扩展屏不在当前桌面布局中，请重试。");
        return new BorrowedDisplaySnapshot {
            Target = target, Display = display, Bounds = bounds, RefreshRate = refreshRate, Layout = layout
        };
    }

    private void ValidateBorrowedPrimaryFollowPreflight(string endpoint, string identity, BorrowedDisplaySnapshot snapshot)
    {
        if (string.IsNullOrEmpty(identity))
            throw new InvalidOperationException("主串流配对身份尚未准备。");
        if (!IsSlotOccupied(2) && !nearby.HasPendingConnection(2) &&
            (ReadHostInfo(2) != null || ReadSecondaryRuntime() != null))
        {
            var stop = ExecuteDisplayScript("Start-SecondDisplay.ps1", "-Stop -IfIdle");
            if (ReadHostInfo(2) != null || ReadSecondaryRuntime() != null)
                throw new InvalidOperationException(stop.error ?? "上一串流组件尚未退出，请稍候再试。");
        }
        var result = ExecuteDisplayScript("Start-SecondDisplay.ps1",
            "-AudioEndpoint " + endpoint + " -ReusePrimaryIdentity -IdentityToken " + identity +
            " -BorrowedPrimaryTargetBase64 " + EncodeDisplayTarget(snapshot.Target) +
            " -ValidateBorrowedPrimaryTarget");
        if (!result.status)
            throw new InvalidOperationException(result.error ?? "借用原扩展屏预检失败，请重试。");
    }

    private BorrowedDisplaySnapshot ValidateBorrowedPrimaryReuse(string endpoint, string boundTarget)
    {
        if (!string.Equals(ReadAudioBinding(), endpoint, StringComparison.OrdinalIgnoreCase) ||
            ReadHostInfo(2) == null || !HasActiveStreamTransport(2))
            throw new InvalidOperationException("已借用的专用捕获连接状态已变化，请重试。");
        return CaptureBorrowedPrimarySnapshot(2, boundTarget);
    }

    private BorrowedDisplaySnapshot ValidateBorrowedPrimaryReturn(string expectedTarget)
    {
        var primaryInfo = ReadHostInfo(1);
        var uuid = primaryInfo == null ? null : primaryInfo.SelectSingleNode("uniqueid");
        Guid hostId;
        if (uuid == null || !Guid.TryParse(uuid.InnerText, out hostId))
            throw new InvalidOperationException("主串流服务未就绪，暂时无法切回常规声音通道。");
        if (IsSlotOccupied(1))
            throw new InvalidOperationException("主串流通道正在使用，请先释放该通道。");
        return CaptureBorrowedPrimarySnapshot(2, expectedTarget);
    }

    private void RestoreBorrowedPrimaryDisplay(BorrowedDisplaySnapshot snapshot)
    {
        string current = TabletDisplay.DisplayPaths.ActiveVirtualDisplay(snapshot.Target);
        if (string.IsNullOrEmpty(current))
        {
            EnsureMttAdapterEnabled();
            current = TabletDisplay.DisplayPaths.EnableVirtual(true, snapshot.Target, null);
        }
        if (string.IsNullOrEmpty(current) ||
            !string.Equals(TabletDisplay.DisplayPaths.VirtualTarget(current, true), snapshot.Target, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("原扩展屏目标不可用，已取消切换。");
        int rate;
        Rectangle bounds = ScreenArrangement.Read(current, out rate);
        bool sizeChanged = bounds.Width != snapshot.Bounds.Width || bounds.Height != snapshot.Bounds.Height;
        if (sizeChanged || rate != snapshot.RefreshRate)
        {
            int modeResult = ScreenArrangement.SetResolution(current, snapshot.Bounds.Width, snapshot.Bounds.Height,
                snapshot.RefreshRate > 0 ? (int?)snapshot.RefreshRate : null);
            if (modeResult != 0)
                throw new InvalidOperationException("无法恢复原扩展屏分辨率和刷新率，已取消切换。");
            if (sizeChanged) Thread.Sleep(350);
            bounds = ScreenArrangement.Read(current, out rate);
        }
        if ((bounds.X != snapshot.Bounds.X || bounds.Y != snapshot.Bounds.Y) && snapshot.Layout != null &&
            !ScreenArrangement.PreservePositions(snapshot.Layout, current))
            throw new InvalidOperationException("无法恢复原扩展屏桌面位置，已取消切换。");
        current = TabletDisplay.DisplayPaths.ActiveVirtualDisplay(snapshot.Target);
        bounds = ScreenArrangement.Read(current, out rate);
        Rectangle main = ScreenArrangement.Read(Screen.PrimaryScreen.DeviceName);
        if (string.IsNullOrEmpty(current) ||
            !string.Equals(TabletDisplay.DisplayPaths.VirtualTarget(current, true), snapshot.Target, StringComparison.OrdinalIgnoreCase) ||
            bounds != snapshot.Bounds || rate != snapshot.RefreshRate || main.IsEmpty || bounds.IntersectsWith(main))
            throw new InvalidOperationException("原扩展屏模式或位置与切换前不一致，已取消切换。");
    }

    private void TryRestoreBorrowedPrimaryDisplay(BorrowedDisplaySnapshot snapshot)
    {
        try { RestoreBorrowedPrimaryDisplay(snapshot); }
        catch (Exception error) { Trace.TraceWarning(error.Message); }
    }

    private void PrepareFollowTransition(int slot, string identity)
    {
        string endpoint = audioFollow.FollowEndpoint;
        if (endpoint == null)
            throw new InvalidOperationException("专用播放端点或仅捕获串流组件未就绪，请检查虚拟音频设备。");
        if (slot == 1)
        {
            PrepareSlot(2, endpoint, identity, true);
            return;
        }

        ValidateSecondaryTransition(endpoint);
    }

    private void ValidateSecondaryTransition(string endpoint)
    {
        // The ordinary and capture-only secondary hosts share the same ports.
        Rectangle capture = ReadStreamCapture(2);
        if (!HasActiveStreamTransport(2) || capture.IsEmpty ||
            capture != ScreenArrangement.Read(ReadSecondaryDisplay()))
            throw new InvalidOperationException("当前副屏尚未确认独立捕获，请检查虚拟显示驱动后重试。");
        var result = ExecuteDisplayScript("Start-SecondDisplay.ps1", "-ValidateSecondaryTransition" +
            (endpoint == null ? "" : " -AudioEndpoint " + endpoint));
        if (!result.status) throw new InvalidOperationException(result.error);
    }

    private bool TryChangeLiveAudioMode(int slot, string id, string mode, CameraPreview.DeviceState device, out object result, AudioTiming timing)
    {
        result = null;
        long phaseStart = Stopwatch.GetTimestamp();
        var probe = ProbeSlotLiveAudio(slot, device, false);
        if (probe == null || probe.Engine != "live" || !probe.HostVerified ||
            probe.SessionId <= 0 || device.Session == null)
            probe = ProbeSlotLiveAudio(slot, device, true);
        if (probe != null && probe.Engine == "unreachable")
        {
            Thread.Sleep(150);
            probe = ProbeSlotLiveAudio(slot, device, true);
        }
        if (timing != null) timing.Add("probe", phaseStart);
        if (probe == null)
            throw new InvalidOperationException("无法核验主串流实时音源控制状态，为防止误断连已拒绝切换，请重试。");

        // Only positively identified legacy hosts/configs/sessions may stay on the legacy channel.
        if (probe.Engine == "legacy-host" || probe.Engine == "legacy-config" ||
            probe.Engine == "legacy-session")
        {
            object marker;
            if (device.Session != null && knownLiveSessions.TryGetValue(device.Session, out marker))
                throw new InvalidOperationException("当前串流曾确认支持实时切换，接口状态已变化，已拒绝切换。");
            return false;
        }

        if (probe.Engine == "unverified-host")
            throw new InvalidOperationException(probe.Diagnostic ?? "无法核验主串流 TLS 证书身份，已拒绝切换。");
        if (probe.Engine == "auth-required")
            throw new InvalidOperationException("主串流已支持同串流实时切换，请先在上方输入 Sunshine 账号密码解锁授权后重试。");
        if (probe.Engine == "forbidden")
            throw new InvalidOperationException("主串流拒绝了本地回环控制请求。");
        if (probe.Engine == "unreachable")
            throw new InvalidOperationException("主串流本地控制接口暂时不可达，为防止误断连已中止切换：" + (probe.Diagnostic ?? "请确认串流服务正常后重试。"));
        if (probe.Engine == "protocol-error")
            throw new InvalidOperationException("主串流本地控制接口返回异常响应，为防止误断连已中止切换：" + (probe.Diagnostic ?? "请重试。"));
        if (probe.Engine == "unknown-host")
            throw new InvalidOperationException(probe.Diagnostic ?? "无法确认主串流版本与证书配置，为防止误断连已拒绝回落传统通道。");
        if (probe.Engine != "live")
            throw new InvalidOperationException(probe.Diagnostic ?? "无法安全绑定当前设备的活跃串流会话，请重试。");

        string targetSink = null;
        string previousMode = string.IsNullOrEmpty(probe.Mode) ? "both" : probe.Mode;
        string previousSink = probe.ActiveSink;
        bool wasFollow;
        bool needEnableClientAudio = false;

        phaseStart = Stopwatch.GetTimestamp();
        lock (displayLifecycle)
        {
            if (timing != null) timing.Add("preflightDisplayLock", phaseStart);
            var current = owner.GetDeviceState(slot);
            if (!ReferenceEquals(current.Session, device.Session) || current.Id != id)
                throw new InvalidOperationException("设备连接已变化，请重试。");

            wasFollow = ReadFollow(settings => settings.AppliesTo(id));
            if (mode == "follow")
            {
                if (ReadFollow(settings => settings.Enabled && !settings.AppliesTo(id)))
                    throw new InvalidOperationException("声音跟随同一时间只支持一台副屏，请先关闭另一台副屏的声音跟随。");
                if (current.Audio != true)
                {
                    if (current.SavedAudio != true)
                        owner.SetAudioMode(slot, true, current.Session);
                    throw new InvalidOperationException("平板本次串流启动时处于静音状态，已自动恢复声音开关；请手动断开重连一次，之后即可免断连实时切换。");
                }
                phaseStart = Stopwatch.GetTimestamp();
                targetSink = audioFollow.LiveFollowEndpoint;
                if (!AudioFollowDisplay.EndpointReady(targetSink))
                {
                    AudioFollowDisplay.InvalidateEndpointCache();
                    targetSink = audioFollow.LiveFollowEndpoint;
                }
                if (string.IsNullOrEmpty(targetSink))
                    throw new InvalidOperationException("专用虚拟音频端点未就绪，请检查 Windows 11 24H2 及 VB-CABLE 驱动。");
                if (timing != null) timing.Add("endpoint", phaseStart);
                string activeDisplay = ReadDisplayForSlot(slot, ReadSecondaryDisplay());
                if (!IsIndependentExtendedDisplay(slot, activeDisplay))
                    throw new InvalidOperationException("当前副屏不是独立的扩展显示，无法开启声音跟随。");
            }
            else if (mode == "both" && current.Audio != true && current.SavedAudio != true)
            {
                needEnableClientAudio = true;
            }
        }

        if (needEnableClientAudio)
            owner.SetAudioMode(slot, true, device.Session);

        var endpoint = ResolveLiveHostEndpoint(slot);
        if (endpoint == null)
            throw new InvalidOperationException("主串流本地控制配置缺失，无法执行实时切换。");

        phaseStart = Stopwatch.GetTimestamp();
        var sw = liveAudioClient.SwitchSource(endpoint, probe.SessionId, mode, targetSink);
        if (timing != null) timing.Add("switch", phaseStart);
        if (!sw.Ok)
        {
            AudioFollowDisplay.InvalidateEndpointCache();
            Interlocked.Exchange(ref liveSlotStates[slot - 1], null);
            ProbeSlotLiveAudio(slot, owner.GetDeviceState(slot), true);
            throw new InvalidOperationException("同串流实时音源切换失败：" + (sw.Error ?? "请重试") + "（未执行重连，请刷新当前声音状态）。");
        }

        bool sessionChangedMidSwitch = false;
        Exception configurationError = null;
        phaseStart = Stopwatch.GetTimestamp();
        lock (displayLifecycle)
        lock (audioFollowLock)
        {
            if (timing != null) timing.Add("commitDisplayLock", phaseStart);
            var after = owner.GetDeviceState(slot);
            if (!ReferenceEquals(after.Session, device.Session) || after.Id != id)
            {
                sessionChangedMidSwitch = true;
            }
            else
            {
                phaseStart = Stopwatch.GetTimestamp();
                try
                {
                    if (mode == "follow")
                        audioFollow.ConfigureLive(id, slot, true);
                    else if (wasFollow)
                        audioFollow.ConfigureLive(id, slot, false);
                    else
                        audioFollow.Restore();
                }
                catch (Exception cfgError)
                {
                    configurationError = cfgError;
                }

                if (timing != null) timing.Add("configure", phaseStart);
                if (configurationError == null)
                {
                    liveSlotStates[slot - 1] = new LiveSlotAudioState
                    {
                        Engine = "live",
                        DeviceId = id,
                        SessionRef = after.Session,
                        SessionId = probe.SessionId,
                        Mode = string.IsNullOrEmpty(sw.Mode) ? mode : sw.Mode,
                        ActiveMode = sw.ActiveMode,
                        ActiveSink = sw.ActiveSink,
                        SwitchGeneration = sw.SwitchGeneration,
                        HostVerified = true,
                        AuthRequired = false,
                        CheckedUtc = DateTime.UtcNow
                    };

                    phaseStart = Stopwatch.GetTimestamp();
                    UpdateAudioFollow();
                    if (timing != null) timing.Add("route", phaseStart);
                }
            }
        }

        if (sessionChangedMidSwitch || configurationError != null)
        {
            var rollback = liveAudioClient.SwitchSource(endpoint, probe.SessionId, previousMode,
                previousMode == "follow" ? previousSink : null);
            Interlocked.Exchange(ref liveSlotStates[slot - 1], null);
            string reason = sessionChangedMidSwitch ? "切换期间设备连接已变化。" : "保存或应用声音跟随策略失败。";
            throw new InvalidOperationException(reason +
                (rollback.Ok ? "已恢复原音源。" : "恢复原音源失败，请刷新状态后重试。"), configurationError);
        }

        phaseStart = Stopwatch.GetTimestamp();
        result = DescribeAudioMode(timing);
        if (timing != null) timing.Add("describe", phaseStart);
        return true;
    }

    private object DescribeAudioMode(AudioTiming timing = null, bool nonBlocking = false)
    {
        var primaryDevice = owner.GetDeviceState(1);
        var secondaryDevice = owner.GetDeviceState(2);
        var slot1 = primaryDevice.Available ? ProbeSlotLiveAudio(1, primaryDevice, false) : null;
        var slot2 = secondaryDevice.Available ? ProbeSlotLiveAudio(2, secondaryDevice, false) : null;

        long availabilityStarted = Stopwatch.GetTimestamp();
        bool legacyAvailable = audioFollow.FollowEndpoint != null;
        bool liveAvailable = audioFollow.LiveFollowEndpoint != null;
        if (timing != null) timing.Add("describeAvailability", availabilityStarted);
        if (nonBlocking)
        {
            if (!Monitor.TryEnter(audioFollowLock)) return null;
        }
        else Monitor.Enter(audioFollowLock);
        try
        {
            string second = ReadSecondaryDisplay();
            string bound = ReadAudioBinding();
            bool followActive = audioFollow.IsLiveSwitch
                ? LiveAudioFollowActive(audioFollow.FollowSlot, ReadDisplayForSlot(audioFollow.FollowSlot, second))
                : AudioFollowActive(bound, second);
            string status = audioFollow.StorageFailed ? "声音跟随设置无法读取。" :
                audioFollow.Recovering ? "等待已路由的应用恢复原输出。" :
                audioFollow.IsLiveSwitch
                    ? (followActive ? (audioFollow.RoutingStatus ?? "正在按应用窗口所在屏幕切换声音（同串流）。") : "正在等待同串流声音跟随通道就绪。")
                : !legacyAvailable && !liveAvailable ? "声音跟随需要 Windows 11 24H2 或更新版本，以及可用的专用音频通道。" :
                !audioFollow.Enabled ? (audioFollow.ActiveRouteCount != 0 ? "正在恢复应用原输出。" :
                    bound == null ? null : "已恢复应用原输出。下次连接改用常规声音通道。") :
                followActive ? audioFollow.RoutingStatus : "等待设备连接到专用音频通道。";

            var slots = new Dictionary<string, object>();
            if (slot1 != null) slots["1"] = FormatSlotAudio(slot1);
            if (slot2 != null) slots["2"] = FormatSlotAudio(slot2);

            return new
            {
                followDevice = audioFollow.FollowDeviceId,
                available = legacyAvailable,
                liveAvailable = liveAvailable,
                liveSwitch = audioFollow.IsLiveSwitch,
                captureBound = bound != null,
                status = status,
                slots = slots
            };
        }
        finally { Monitor.Exit(audioFollowLock); }
    }

    private static object FormatSlotAudio(LiveSlotAudioState state)
    {
        return new
        {
            engine = state.Engine,
            deviceId = state.DeviceId,
            sessionId = state.SessionId,
            mode = state.Mode,
            activeMode = state.ActiveMode,
            activeSink = state.ActiveSink,
            switchGeneration = state.SwitchGeneration,
            hostVerified = state.HostVerified,
            authRequired = state.AuthRequired,
            diagnostic = state.Diagnostic
        };
    }

    private string PreparePrimaryAudioIdentity(string endpoint = null)
    {
        if (closing) throw new InvalidOperationException("控制台正在退出。");
        if (endpoint == null)
        {
            lock (displayLifecycle) endpoint = audioFollow.FollowEndpoint;
        }
        if (endpoint == null) throw new InvalidOperationException("专用播放端点或仅捕获串流组件未就绪。");
        var id = Guid.NewGuid().ToString("N");
        DisplayScriptResult result;
        using (var current = Process.GetCurrentProcess())
        {
            result = ExecuteDisplayScript("Start-SecondDisplay.ps1",
                "-AudioEndpoint " + endpoint + " -PreparePrimaryIdentity -IdentityToken " + id +
                " -IdentityOwnerPid " + current.Id + " -IdentityOwnerStarted " +
                current.StartTime.ToUniversalTime().Ticks + " -IdentityCancelEvent " + identityCancelName);
        }
        if (!result.status)
        {
            DiscardPrimaryAudioIdentity(id);
            throw new InvalidOperationException("准备主串流配对身份失败：" + result.error);
        }
        return id;
    }

    private static void DiscardPrimaryAudioIdentity(string identity)
    {
        if (identity == null) return;
        try
        {
            var cleanup = ExecuteDisplayScript("Start-SecondDisplay.ps1", "-DiscardPrimaryIdentity -IdentityToken " + identity);
            if (!cleanup.status) Trace.TraceWarning(cleanup.error);
        }
        catch (Exception error) { Trace.TraceWarning(error.Message); }
    }

    private int ConnectDevice(Guid device, int pairedSlot = 0, NearbyDevices.Device liveTarget = null,
        string identity = null, bool preparedCapture = false, bool keepSecondaryDisplay = false,
        string borrowedPrimaryTarget = null)
    {
        lock (connectLifecycle)
        {
            bool following;
            string endpoint = null;
            lock (displayLifecycle)
            {
                RequireDisplayPreparationAvailable();
                if (!ReadFollow(settings => settings.AppliesTo(device.ToString("D"))) &&
                    (IsSlotOccupied(2) || nearby.HasPendingConnection(2)) && ReadAudioBinding() != null)
                    throw new InvalidOperationException("当前副屏使用专用声音通道，请先结束其连接。");
                if (ReadFollow(settings => settings.IsLiveSwitch && settings.AppliesTo(device.ToString("D"))))
                    lock (audioFollowLock) audioFollow.CancelFollow(device.ToString("D"));
                following = ReadFollow(settings => settings.AppliesTo(device.ToString("D")) && !settings.IsLiveSwitch);
                if (following)
                {
                    endpoint = ReadFollow(settings => settings.Endpoint);
                    if (IsSlotOccupied(1) || IsSlotOccupied(2) || nearby.HasPendingConnection(1) ||
                        nearby.HasPendingConnection(2))
                        throw new InvalidOperationException("声音跟随限单台副屏，请结束当前连接后再连接。");
                }
            }
            string ownedIdentity = null;
            string id = device.ToString("D");
            try
            {
                if (following && endpoint == null)
                    throw new InvalidOperationException("专用播放端点或仅捕获串流组件未就绪。");
                bool usesPrimary;
                lock (displayLifecycle)
                {
                    usesPrimary = ReadFollow(settings => settings.AppliesTo(id)) && ReadFollow(settings => settings.ReusesPrimary);
                    if (endpoint == null && pairedSlot == 0)
                        ordinaryRecoverySlots.TryGetValue(id, out pairedSlot);
                    if (following && usesPrimary && borrowedPrimaryTarget == null && IsManagedDisplay())
                        borrowedPrimaryTarget = FindPrimaryTarget();
                }
                if (usesPrimary && identity == null && !preparedCapture) ownedIdentity = PreparePrimaryAudioIdentity(endpoint);
                return nearby.Connect(device, IsSlotOccupied, HasControlViewer,
                    slot => PrepareSlot(slot, endpoint, identity ?? ownedIdentity, false, preparedCapture,
                        keepSecondaryDisplay, slot == 2 ? borrowedPrimaryTarget : null),
                    endpoint == null ? pairedSlot : 2, liveTarget, NearbyDevices.LogReconnect);
            }
            catch (Exception error)
            {
                if (liveTarget != null || !following) throw;
                lock (displayLifecycle)
                {
                    if (ReadFollow(settings => settings.ReusesPrimary)) ordinaryRecoverySlots[id] = 1;
                    else ordinaryRecoverySlots[id] = 2;
                    try { lock (audioFollowLock) audioFollow.CancelFollow(id); }
                    catch (Exception rollback)
                    {
                        if (error is DisplayPreparationException)
                            NearbyDevices.LogReconnect("display preparation rollback failed: " + rollback.GetType().Name);
                        else
                            throw new InvalidOperationException(error.Message + "。恢复声音模式时出错：" + rollback.Message, error);
                    }
                }
                if (error is DisplayPreparationException) throw;
                throw new InvalidOperationException(error.Message.TrimEnd('。') +
                    "。已退出声音跟随，重试可使用原配对连接。", error);
            }
            finally { DiscardPrimaryAudioIdentity(ownedIdentity); }
        }
    }

    private Guid PrepareSlot(int slot, string audioEndpoint, string identity = null,
        bool preflight = false, bool preparedCapture = false, bool keepSecondaryDisplay = false,
        string borrowedPrimaryTarget = null)
    {
        lock (displayLifecycle)
        {
            RequireDisplayPreparationAvailable();
            ProtectPreparedDisplays();
            var info = ReadHostInfo(slot);
            if (closing) throw new InvalidOperationException("控制台正在退出。");
            if (slot == 1 && IsPrimaryTargetBorrowed())
            {
                if (IsSlotOccupied(2) || nearby.HasPendingConnection(2))
                    throw new InvalidOperationException("当前扩展屏正由专用声音通道使用，请先结束其连接。");
                var stop = ExecuteDisplayScript("Start-SecondDisplay.ps1", "-StopCapture -IfIdle");
                if (IsPrimaryTargetBorrowed())
                    throw new InvalidOperationException(stop.error ?? "专用捕获尚未释放原扩展屏目标，请稍候再试。");
            }
            if (slot == 2)
            {
                if (audioEndpoint != null && ((!preflight && IsSlotOccupied(1)) || IsSlotOccupied(2) ||
                    !string.Equals(audioEndpoint, preflight ? audioFollow.FollowEndpoint : ReadFollow(settings => settings.Endpoint),
                        StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("连接状态或专用端点已变化，请重试。");
                if (borrowedPrimaryTarget != null && (!IsManagedDisplay() ||
                    !string.Equals(borrowedPrimaryTarget, FindPrimaryTarget(), StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("无法确认借用的主路虚拟屏目标。");
                if (preparedCapture)
                {
                    bool boundPrimary, boundBorrowed;
                    string boundTarget, boundToken;
                    string bound = ReadAudioBinding(out boundPrimary, out boundBorrowed, out boundTarget, out boundToken);
                    if (info == null || ReadSecondaryDisplay() == null ||
                        !string.Equals(audioEndpoint, bound, StringComparison.OrdinalIgnoreCase) ||
                        (borrowedPrimaryTarget != null && (!boundBorrowed ||
                            !string.Equals(boundTarget, borrowedPrimaryTarget, StringComparison.OrdinalIgnoreCase))))
                        throw new InvalidOperationException("已核验的专用捕获已退出或发生变化，请重试。");
                }
                if (!preparedCapture && info != null && (preflight || audioEndpoint != null && ReadFollow(settings => settings.ReusesPrimary) ||
                    borrowedPrimaryTarget != null ||
                    !string.Equals(audioEndpoint, ReadAudioBinding(), StringComparison.OrdinalIgnoreCase)))
                {
                    var stop = ExecuteDisplayScript("Start-SecondDisplay.ps1",
                        keepSecondaryDisplay ? "-Stop -IfIdle -KeepDisplay" : "-Stop -IfIdle");
                    if (ReadHostInfo(2) != null)
                        throw new InvalidOperationException(stop.error ?? "上一串流组件尚未退出，请稍候再连接。");
                    info = null;
                }
            }
            if (slot == 2 && (info == null || ReadSecondaryDisplay() == null))
            {
                string arguments;
                if (borrowedPrimaryTarget != null)
                {
                    if (audioEndpoint == null || identity == null)
                        throw new InvalidOperationException("主串流配对身份尚未准备。");
                    string activeBorrowed = TabletDisplay.DisplayPaths.ActiveVirtualDisplay(borrowedPrimaryTarget);
                    if (string.IsNullOrEmpty(activeBorrowed))
                    {
                        EnsureMttAdapterEnabled();
                        activeBorrowed = TabletDisplay.DisplayPaths.EnableVirtual(true, borrowedPrimaryTarget, null);
                    }
                    if (string.IsNullOrEmpty(activeBorrowed) ||
                        !string.Equals(TabletDisplay.DisplayPaths.VirtualTarget(activeBorrowed, true),
                            borrowedPrimaryTarget, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("电脑未能启用原扩展屏。请检查虚拟屏驱动。");
                    arguments = "-AudioEndpoint " + audioEndpoint + " -ReusePrimaryIdentity -IdentityToken " + identity +
                        " -BorrowedPrimaryTargetBase64 " + EncodeDisplayTarget(borrowedPrimaryTarget);
                }
                else
                {
                    string target = FindPrimaryTarget();
                    arguments = target == null ? "" :
                        "-FirstTargetBase64 " + EncodeDisplayTarget(target);
                    if (audioEndpoint != null)
                    {
                        arguments += " -AudioEndpoint " + audioEndpoint;
                        if (preflight || ReadFollow(settings => settings.ReusesPrimary))
                        {
                            if (identity == null) throw new InvalidOperationException("主串流配对身份尚未准备。");
                            arguments += " -ReusePrimaryIdentity -IdentityToken " + identity;
                        }
                    }
                }
                var result = ExecuteDisplayScript("Start-SecondDisplay.ps1", arguments);
                if (!result.status) throw new InvalidOperationException(result.error ?? "暂时无法准备扩展屏。");
                info = ReadHostInfo(slot);
            }
            if (preflight && !string.Equals(audioEndpoint, ReadAudioBinding(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("专用捕获进程未通过端点核验。");
            string currentSecond = ReadSecondaryDisplay();
            string first = ReadPrimaryDisplay(currentSecond);
            string newlyEnabled = null;
            if (slot == 1 && (first == null || !ScreenArrangement.MovableDisplays().Contains(first) ||
                primaryTarget != null && DisplayPaths.HasClonedVirtualOutput(IsManagedDisplay(), primaryTarget, null)))
            {
                bool managed = IsManagedDisplay();
                var previousSources = DisplayPaths.ReadDesktopLayout(true).Sources;
                if (managed) EnsureMttAdapterEnabled();
                string excluded = ReadSlotTarget(2) ?? DisplayPaths.VirtualTarget(currentSecond, true);
                string display = TabletDisplay.DisplayPaths.EnableVirtual(managed, FindPrimaryTarget(), excluded);
                if (display != null && !previousSources.Any(source =>
                    string.Equals(source.Name, display, StringComparison.OrdinalIgnoreCase)))
                    newlyEnabled = display;
                if (display == null && !managed)
                {
                    var result = ExecuteDisplayScript("launch.ps1", "-PrepareDisplay");
                    if (!result.status) throw new InvalidOperationException(result.error);
                    display = ReadPrimaryDisplay(ReadSecondaryDisplay());
                }
                if (display == null)
                    throw new InvalidOperationException("电脑未能启用扩展屏。请检查虚拟屏驱动。");
                FindPrimaryTarget();
            }
            string targetDisplay = slot == 1 ? ReadPrimaryDisplay(ReadSecondaryDisplay()) : ReadSecondaryDisplay();
            Rectangle bounds = ScreenArrangement.Read(targetDisplay);
            if (newlyEnabled != null && string.Equals(newlyEnabled, targetDisplay, StringComparison.OrdinalIgnoreCase) &&
                bounds.Width == 800 && bounds.Height == 600)
            {
                ScreenArrangement.SetResolution(targetDisplay, 1920, 1080, null);
                bounds = ScreenArrangement.Read(targetDisplay);
            }
            Rectangle main = ScreenArrangement.Read(Screen.PrimaryScreen.DeviceName);
            string expectedTarget = ReadSlotTarget(slot);
            if (bounds.IsEmpty || main.IsEmpty || bounds.IntersectsWith(main) ||
                expectedTarget != null && DisplayPaths.HasClonedVirtualOutput(slot == 2 || IsManagedDisplay(), expectedTarget, null) ||
                !ScreenArrangement.MovableDisplays().Contains(targetDisplay) ||
                (slot == 2 && borrowedPrimaryTarget != null &&
                    !string.Equals(DisplayPaths.VirtualTarget(targetDisplay, true), borrowedPrimaryTarget, StringComparison.OrdinalIgnoreCase)) ||
                !DisplayPaths.ReadDesktopLayout().Sources.Any(source => !source.Primary &&
                    string.Equals(source.Name, targetDisplay, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("电脑未能建立独立扩展屏。请重试连接。");
            var uuid = info == null ? null : info.SelectSingleNode("uniqueid");
            Guid hostId;
            if (uuid == null || !Guid.TryParse(uuid.InnerText, out hostId))
                throw new InvalidOperationException("暂时无法读取电脑的连接信息。");
            ProtectPreparedDisplays();
            return hostId;
        }
    }

    private void HandleResolution(HttpListenerRequest request, HttpListenerResponse response, int slot, bool apply)
    {
        lock (displayLifecycle)
        {
            string second = ReadSecondaryDisplay();
            string display = slot == 1 ? ReadPrimaryDisplay(second) : second;
            var device = owner.GetDeviceState(slot);
            var layout = DisplayPaths.ReadDesktopLayout(true);
            var target = layout.FindTarget(ReadSlotTarget(slot));
            if (!device.Available || string.IsNullOrEmpty(device.Id) || device.Id != request.QueryString["id"] ||
                (target != null && target.CloneGroup != null) || string.IsNullOrEmpty(display) || !string.Equals(display, request.QueryString["display"], StringComparison.OrdinalIgnoreCase) ||
                !ScreenArrangement.MovableDisplays().Contains(display) ||
                !layout.Sources.Any(source => !source.Primary && source.Name == display))
            {
                ReplyError(response, 409);
                return;
            }
            if (!apply)
            {
                Reply(response, new JavaScriptSerializer().Serialize(new {
                    modes = ScreenArrangement.Resolutions(display).Select(mode => new {
                        w = mode.Size.Width, h = mode.Size.Height, rates = mode.Rates
                    })
                }));
                return;
            }
            if (idleCleanupActive)
            {
                ReplyError(response, 409);
                return;
            }
            int width, height;
            if (!int.TryParse(request.QueryString["width"], out width) || !int.TryParse(request.QueryString["height"], out height) ||
                width <= 0 || height <= 0)
            {
                ReplyError(response, 400);
                return;
            }
            int? refreshRate = null;
            string requestedRate = request.QueryString["rate"];
            if (requestedRate != null)
            {
                int rate;
                if (!int.TryParse(requestedRate, out rate) || rate < 2)
                {
                    ReplyError(response, 400);
                    return;
                }
                refreshRate = rate;
            }
            string diagnostic;
            int result = ScreenArrangement.SetResolution(display, width, height, refreshRate, out diagnostic);
            var previousMode = layout.Sources.First(source =>
                string.Equals(source.Name, display, StringComparison.OrdinalIgnoreCase));
            if (result == 0 && (previousMode.Width != width || previousMode.Height != height))
            {
                // Windows may reflow neighbouring displays after applying the new mode.
                Thread.Sleep(650);
                ScreenArrangement.PreservePositions(layout, display);
            }
            if (result != 0)
            {
                NearbyDevices.LogReconnect("resolution rejected: width=" + width + ", height=" + height +
                    ", rate=" + (refreshRate.HasValue ? refreshRate.Value.ToString() : "auto") +
                    ", result=" + result + ", " + diagnostic);
                ReplyError(response, 422, "resolution_rejected", "Windows 无法应用此显示模式。");
            }
            else
            {
                DisplayPaths.Invalidate();
                int actualRate;
                Rectangle actual = ScreenArrangement.Read(display, out actualRate);
                Reply(response, new JavaScriptSerializer().Serialize(new {
                    result, w = actual.Width, h = actual.Height, rate = actualRate
                }));
            }
        }
    }

    private static object ReadDesktopLayout(string firstDisplay, string secondaryDisplay,
        string primaryName, string secondaryName)
    {
        try
        {
            var layout = DisplayPaths.ReadDesktopLayout();
            var movable = ScreenArrangement.MovableDisplays();
            bool reliableFirst = firstDisplay != null && (secondaryDisplay != null || movable.Count == 1 ||
                MonitorProbe.ExtendedVirtualDisplays("Parsec").Contains(firstDisplay, StringComparer.OrdinalIgnoreCase));
            return new {
                revision = layout.Revision,
                screens = layout.Sources.Select(screen => {
                    bool isMovable = !screen.Primary && movable.Contains(screen.Name);
                    bool isFirst = isMovable && reliableFirst &&
                        string.Equals(screen.Name, firstDisplay, StringComparison.OrdinalIgnoreCase);
                    bool isSecond = isMovable && string.Equals(screen.Name, secondaryDisplay, StringComparison.OrdinalIgnoreCase);
                    int rate;
                    ScreenArrangement.Read(screen.Name, out rate);
                    return new {
                    id = screen.Name, x = screen.X, y = screen.Y, w = screen.Width, h = screen.Height,
                    primary = screen.Primary, movable = isMovable,
                    slot = isFirst ? 1 : isSecond ? 2 : 0, refreshRate = rate,
                    name = screen.Primary ? "主屏" :
                        isFirst && !string.IsNullOrWhiteSpace(primaryName) ? primaryName :
                        isSecond && !string.IsNullOrWhiteSpace(secondaryName) ? secondaryName :
                        isMovable ? "扩展屏" : "显示器"
                    };
                })
            };
        }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    private sealed class LayoutPosition
    {
        public string id { get; set; }
        public int? x { get; set; }
        public int? y { get; set; }
    }

    private sealed class LayoutRequest
    {
        public string revision { get; set; }
        public LayoutPosition[] positions { get; set; }
    }

    private void ApplyDesktopLayout(HttpListenerRequest request, HttpListenerResponse response)
    {
        if (request.ContentLength64 <= 0 || request.ContentLength64 > 16384) { ReplyError(response, 400); return; }
        LayoutRequest update;
        try
        {
            using (var reader = new StreamReader(request.InputStream, Encoding.UTF8))
                update = new JavaScriptSerializer().Deserialize<LayoutRequest>(reader.ReadToEnd());
        }
        catch (ArgumentException) { ReplyError(response, 400); return; }
        catch (InvalidOperationException) { ReplyError(response, 400); return; }
        if (update == null || update.positions == null || update.positions.Length == 0) { ReplyError(response, 400); return; }

        var layout = DisplayPaths.ReadDesktopLayout();
        if (!string.Equals(update.revision, layout.Revision, StringComparison.Ordinal))
        {
            ReplyError(response, 409, "layout_changed", "Windows 屏幕配置已变化，请重新排列。");
            return;
        }
        var movable = ScreenArrangement.MovableDisplays();
        var positions = new Dictionary<string, Tuple<int, int>>(StringComparer.OrdinalIgnoreCase);
        foreach (var position in update.positions)
        {
            if (position == null || position.id == null || !position.x.HasValue || !position.y.HasValue ||
                Math.Abs((long)position.x.Value) > 30000 || Math.Abs((long)position.y.Value) > 30000 ||
                !movable.Contains(position.id) || positions.ContainsKey(position.id) ||
                !layout.Sources.Any(screen => !screen.Primary &&
                    string.Equals(screen.Name, position.id, StringComparison.OrdinalIgnoreCase))) { ReplyError(response, 400); return; }
            positions.Add(position.id, Tuple.Create(position.x.Value, position.y.Value));
        }
        int primary = Array.FindIndex(layout.Sources, screen => screen.Primary);
        if (primary < 0) { ReplyError(response, 400); return; }
        var rectangles = layout.Sources.Select(screen => {
            Tuple<int, int> position;
            return positions.TryGetValue(screen.Name, out position)
                ? new Rectangle(position.Item1, position.Item2, screen.Width, screen.Height)
                : new Rectangle(screen.X, screen.Y, screen.Width, screen.Height);
        }).ToArray();
        if (!ScreenArrangement.ValidLayout(rectangles, primary))
        {
            // A prepared virtual output may still be attached to Windows while
            // its companion is offline. Move only these verified idle outputs.
            string secondary = ReadSecondaryDisplay();
            string first = ReadPrimaryDisplay(secondary);
            var idle = new List<int>();
            foreach (int slot in new[] { 1, 2 })
            {
                string name = slot == 1 ? first : secondary;
                if (name == null || !movable.Contains(name) || positions.ContainsKey(name) || !IsSlotIdle(slot)) continue;
                int index = Array.FindIndex(layout.Sources, screen => !screen.Primary &&
                    string.Equals(screen.Name, name, StringComparison.OrdinalIgnoreCase));
                if (index >= 0) idle.Add(index);
            }
            var occupied = rectangles.Where((rectangle,index) => !idle.Contains(index)).ToList();
            if (idle.Count == 0 || !ScreenArrangement.ValidLayout(occupied.ToArray(), occupied.IndexOf(rectangles[primary])))
            {
                RejectLayout(response);
                return;
            }
            foreach (int index in idle)
            {
                Rectangle parked = ScreenArrangement.ParkIdleDisplay(rectangles[index], occupied);
                if (parked.IsEmpty)
                {
                    RejectLayout(response);
                    return;
                }
                rectangles[index] = parked;
                occupied.Add(parked);
                positions.Add(layout.Sources[index].Name, Tuple.Create(parked.X, parked.Y));
            }
            if (!ScreenArrangement.ValidLayout(rectangles, primary))
            {
                RejectLayout(response);
                return;
            }
        }

        int result = layout.ApplyPositions(positions);
        response.StatusCode = 200;
        Reply(response, "{\"result\":" + result.ToString(CultureInfo.InvariantCulture) + "}");
    }

    private static void RejectLayout(HttpListenerResponse response)
    {
        ReplyError(response, 422, "layout_rejected", "这个位置与 Windows 当前的完整屏幕布局冲突。请稍移一点后再试。");
    }

    private bool IsSlotIdle(int slot)
    {
        return !IsSlotOccupied(slot) && ReadHostInfo(slot) != null;
    }

    private static string BasicAuthorization(string credentials)
    {
        return "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials));
    }

    private static Dictionary<string, string> ReadDeviceNames()
    {
        if (!File.Exists(DeviceNamesPath)) return new Dictionary<string, string>();
        return new JavaScriptSerializer().Deserialize<Dictionary<string, string>>(File.ReadAllText(DeviceNamesPath));
    }

    private sealed class DisplayScriptResult
    {
        public bool status { get; set; }
        public string error { get; set; }
    }

    private sealed class DisplayPreparationException : Exception
    {
        public DisplayPreparationException(Exception inner) : base("控制台无法启动显示准备程序，请重试。", inner) { }
    }

    private static DisplayScriptResult ExecuteDisplayScript(string scriptName, string arguments)
    {
        try { return RunDisplayScript(scriptName, arguments, 150000); }
        catch (Exception error)
        {
            LogRequestFailure("display preparation failed: " + error.GetType().Name);
            throw new DisplayPreparationException(error);
        }
    }

    private static DisplayScriptResult ExecuteDisplayScriptWithTimeout(string scriptName, string arguments, int timeoutMs)
    {
        try { return RunDisplayScript(scriptName, arguments, timeoutMs); }
        catch (Exception error)
        {
            LogRequestFailure("display preparation failed: " + error.GetType().Name);
            throw new DisplayPreparationException(error);
        }
    }

    private static DisplayScriptResult RunDisplayScript(string scriptName, string arguments, int timeoutMs)
    {
        string directory = AppDomain.CurrentDomain.BaseDirectory;
        string script = Path.Combine(directory, scriptName);
        string scriptArguments = string.Join(" ", arguments.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(argument => Regex.IsMatch(argument, @"\A-[A-Za-z]+\z") ? argument : PowerShellProcess.Quote(argument)));
        var start = PowerShellProcess.StartInfo("try { & " + PowerShellProcess.Quote(script) + " " + scriptArguments +
            "; exit $LASTEXITCODE } catch { [Console]::Error.WriteLine($_.Exception.Message); exit 1 }");
        start.WorkingDirectory = directory;
#if PANEL_HTTP_CHECKS
        if (DisplayProcessFixture != null) DisplayProcessFixture(start);
#endif
        using (var launcher = Process.Start(start))
        {
            var output = launcher.StandardOutput.ReadToEndAsync();
            var diagnostics = launcher.StandardError.ReadToEndAsync();
            if (!launcher.WaitForExit(timeoutMs))
            {
                try { launcher.Kill(); }
                catch (InvalidOperationException) { }
                return new DisplayScriptResult { status = false, error = "Display script timed out（显示脚本执行超时）" };
            }

            // A descendant may still hold a pipe. The launcher exit code is authoritative.
            System.Threading.Tasks.Task.WaitAll(new System.Threading.Tasks.Task[] { output, diagnostics }, 1000);
            string error = launcher.ExitCode == 0 ? null :
                (Array.FindLast((output.IsCompleted ? output.Result : "").Split('\n'),
                    line => !string.IsNullOrWhiteSpace(line)) ??
                (diagnostics.IsCompleted ? diagnostics.Result.Trim() : "")).Trim();
            if (launcher.ExitCode != 0 && string.IsNullOrEmpty(error))
                error = "显示脚本执行失败（退出码 " + launcher.ExitCode + "）。";
            if (launcher.ExitCode == 0) DisplayPaths.Invalidate();
            return new DisplayScriptResult { status = launcher.ExitCode == 0, error = error };
        }
    }

    private void RelayPairing(HttpListenerResponse response, string body, string suppliedAuthorization = null,
        string upstreamPath = "/api/pin", bool secondDisplay = false)
    {
#if PANEL_HTTP_CHECKS
        if (PairingFixture != null)
        {
            var fixture = PairingFixture();
            ReplyPairing(response, fixture.Item1, fixture.Item2, fixture.Item3, !secondDisplay);
            return;
        }
#endif
        string directory = AppDomain.CurrentDomain.BaseDirectory;
        string settings = Path.Combine(directory, "managed.json");
        bool managed = File.Exists(settings);
        if (!managed) settings = Path.Combine(directory, "existing-sunshine.json");
        string secondary = SecondaryRuntimeDirectory;
        if (secondDisplay && ReadAudioBinding() != null)
        {
            var runtime = new JavaScriptSerializer().Deserialize<SecondaryRuntime>(
                File.ReadAllText(Path.Combine(SecondaryRuntimeDirectory, "runtime.json")));
            if (runtime.primaryIdentity)
            {
                ReplyError(response, 409);
                return;
            }
        }
        if (secondDisplay ? !File.Exists(Path.Combine(SecondaryRuntimeDirectory, "runtime.json")) : !File.Exists(settings))
        {
            ReplyError(response, 404);
            return;
        }
        try
        {
            string authorization = secondDisplay ? null : suppliedAuthorization ?? existingSunshineAuthorization;
            if (managed || secondDisplay)
            {
                string secret = File.ReadAllText(Path.Combine(secondDisplay ? secondary : directory, "pairing-secret"));
                byte[] password = ProtectedData.Unprotect(Convert.FromBase64String(secret), null, DataProtectionScope.CurrentUser);
                authorization = BasicAuthorization("tabletdisplay:" + Encoding.UTF8.GetString(password));
            }
            else if (authorization == null)
            {
                string savedAuthorization = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "TabletDisplay", "existing-pairing-access");
                if (File.Exists(savedAuthorization))
                {
                    byte[] encrypted = Convert.FromBase64String(File.ReadAllText(savedAuthorization));
                    byte[] credentials = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
                    authorization = BasicAuthorization(Encoding.UTF8.GetString(credentials));
                }
            }
            if (authorization == null)
            {
                ReplyError(response, 401);
                return;
            }
            string certificatePath = secondDisplay ? Path.Combine(secondary, "certificate.pem") :
                new JavaScriptSerializer().Deserialize<Dictionary<string, string>>(File.ReadAllText(settings))["sunshineCertificate"];
            string certificate = File.ReadAllText(certificatePath)
                .Replace("-----BEGIN CERTIFICATE-----", "").Replace("-----END CERTIFICATE-----", "");
            using (var expected = new X509Certificate2(Convert.FromBase64String(certificate)))
            {
                string port = ((secondDisplay ? secondaryBasePort : primaryBasePort) + 1).ToString(CultureInfo.InvariantCulture);
                var request = (HttpWebRequest)WebRequest.Create("https://127.0.0.1:" + port + upstreamPath);
                request.Proxy = null;
                request.AllowAutoRedirect = false;
                request.KeepAlive = false;
                request.ServicePoint.Expect100Continue = false;
                // Sunshine waits up to 10 seconds by default for the client's pairing handshake.
                request.Timeout = request.ReadWriteTimeout = body != null && upstreamPath == "/api/pin" ? 15000 : 4000;
                request.ServerCertificateValidationCallback = (sender, actual, chain, errors) =>
                    actual != null && LiveAudioHostClient.FixedTimeEquals(
                        LiveAudioHostClient.ComputeCertSha256(expected),
                        LiveAudioHostClient.ComputeCertSha256(actual));
                request.Headers[HttpRequestHeader.Authorization] = authorization;
                if (body != null)
                {
                    request.Method = "POST";
                    request.ContentType = "application/json";
                    byte[] payload = Encoding.UTF8.GetBytes(body);
                    request.ContentLength = payload.Length;
                    using (var stream = request.GetRequestStream()) stream.Write(payload, 0, payload.Length);
                }
                using (var reply = (HttpWebResponse)request.GetResponse())
                using (var reader = new StreamReader(reply.GetResponseStream(), Encoding.UTF8))
                {
                    if (!ReplyPairing(response, (int)reply.StatusCode, reply.ContentType, reader.ReadToEnd(), false)) return;
                    if (!managed && suppliedAuthorization != null)
                    {
                        existingSunshineAuthorization = suppliedAuthorization;
                        liveSlotStates[0] = null;
                    }
                }
            }
        }
        catch (WebException error)
        {
            using (var upstream = error.Response as HttpWebResponse)
            {
                bool renew = !secondDisplay && !managed && upstream != null && upstream.StatusCode == HttpStatusCode.Unauthorized;
                if (renew && suppliedAuthorization == null) existingSunshineAuthorization = null;
                if (renew)
                    ReplyPairing(response, 401, upstream.ContentType, ReadPairingErrorBody(upstream), true);
                else ReplyError(response, 502);
            }
        }
        catch (IOException) { ReplyError(response, 502); }
        catch (UnauthorizedAccessException) { ReplyError(response, 503); }
        catch (CryptographicException) { ReplyError(response, 503); }
    }

    private static string ReadPairingErrorBody(HttpWebResponse upstream)
    {
        try
        {
            using (var reader = new StreamReader(upstream.GetResponseStream(), Encoding.UTF8))
                return reader.ReadToEnd();
        }
        catch (IOException) { return ""; }
        catch (WebException) { return ""; }
    }

    private static bool ReplyPairing(HttpListenerResponse response, int status, string contentType, string body, bool renew)
    {
        bool valid = false;
        string value = body.Trim();
        if (value.StartsWith("{", StringComparison.Ordinal) && value.EndsWith("}", StringComparison.Ordinal) &&
            string.Equals((contentType ?? "").Split(';')[0].Trim(), "application/json", StringComparison.OrdinalIgnoreCase))
        {
            try { valid = new JavaScriptSerializer().DeserializeObject(value) is IDictionary<string, object>; }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
        }
        if (status == 401 && renew)
            ReplyError(response, valid ? 401 : 502, "pairing_auth_required", "请验证 Sunshine 配对授权。");
        else if (status >= 200 && status < 300 && valid)
        {
            Reply(response, body);
            return true;
        }
        else ReplyError(response, 502);
        return false;
    }

    private static object Rect(Rectangle value)
    {
        return new { x = value.X, y = value.Y, w = value.Width, h = value.Height };
    }

    private static object Mode(CameraPreview.StreamMode mode)
    {
        return mode == null ? null : new { width = mode.Width, height = mode.Height, fps = mode.Fps };
    }

    private static void ReplyError(HttpListenerResponse response, int status, string code = null, string error = null)
    {
        object started;
        if (startedResponses.TryGetValue(response, out started))
        {
            NearbyDevices.LogReconnect("control panel response interrupted after writing started");
            response.Abort();
            return;
        }
        switch (status)
        {
            case 400: code = code ?? "invalid_request"; error = error ?? "请求参数无效，请检查后重试。"; break;
            case 401: code = code ?? "pairing_auth_required"; error = error ?? "请验证 Sunshine 配对授权。"; break;
            case 403: code = code ?? "session_expired"; error = error ?? "控制台会话已失效，请关闭旧页面并从系统托盘重新打开控制面板"; break;
            case 404: code = code ?? "not_found"; error = error ?? "控制台没有找到所请求的功能。"; break;
            case 409: code = code ?? "conflict"; error = error ?? "设备或屏幕状态已变化，请刷新后重试。"; break;
            case 413: code = code ?? "request_too_large"; error = error ?? "输入内容超过大小限制。"; break;
            case 415: code = code ?? "unsupported_content_type"; error = error ?? "请求格式不受支持。"; break;
            case 500: code = code ?? "internal_error"; error = error ?? "控制台处理请求时出错，请重试。"; break;
            case 502: code = code ?? "pairing_upstream_invalid"; error = error ?? "Sunshine 未返回有效的配对结果，请重试。"; break;
            case 503: code = code ?? "unavailable"; error = error ?? "控制台功能暂时不可用，请稍后重试。"; break;
        }
        response.StatusCode = status;
        Reply(response, new JavaScriptSerializer().Serialize(new { code, error }));
    }

    private static void Reply(HttpListenerResponse response, string json)
    {
        Reply(response, Encoding.UTF8.GetBytes(json), "application/json; charset=utf-8");
    }

    private static void Reply(HttpListenerResponse response, byte[] bytes, string type)
    {
        response.ContentType = type;
        response.ContentLength64 = bytes.Length;
        WriteResponse(response, bytes);
    }

    private static void WriteResponse(HttpListenerResponse response, byte[] bytes)
    {
        startedResponses.GetOrCreateValue(response);
        try { response.OutputStream.Write(bytes, 0, bytes.Length); }
        catch (HttpListenerException error) { AbortResponse(response, error); }
        catch (IOException error) { AbortResponse(response, error); }
        catch (ObjectDisposedException error) { AbortResponse(response, error); }
    }

    private static void AbortResponse(HttpListenerResponse response, Exception error)
    {
        NearbyDevices.LogReconnect("control panel response stream failed: " + error.GetType().Name);
        response.Abort();
    }

    private const int ExitDisconnectTimeoutMs = 2000;
    private const int ExitScriptTimeoutMs = 12000;
    private const int ExitLockTimeoutMs = 2000;

    private static void MaintainCaptureIdentity(string operation, int timeoutMs = 150000)
    {
        try
        {
            var result = timeoutMs == 150000
                ? ExecuteDisplayScript("Start-SecondDisplay.ps1", operation)
                : ExecuteDisplayScriptWithTimeout("Start-SecondDisplay.ps1", operation, timeoutMs);
            if (!result.status) Trace.TraceWarning(result.error);
        }
        catch (Exception error) { Trace.TraceWarning(error.Message); }
    }

    private void RunExitSecondaryScript(string operation)
    {
#if PANEL_HTTP_CHECKS
        if (ExitScriptFixture != null)
        {
            ExitScriptFixture(operation, ExitScriptTimeoutMs);
            return;
        }
#endif
        MaintainCaptureIdentity(operation, ExitScriptTimeoutMs);
    }

    private bool IsExitSlotOccupied(int slot)
    {
#if PANEL_HTTP_CHECKS
        if (SlotOccupiedFixture != null) return SlotOccupiedFixture(slot);
#endif
        return IsSlotOccupied(slot);
    }

    private void DisconnectActiveSlotsOnExit()
    {
        bool waitSlot1 = false, waitSlot2 = false;
        for (int slot = 1; slot <= 2; slot++)
        {
            try
            {
#if PANEL_HTTP_CHECKS
                CameraPreview.DeviceState device = DeviceStateFixture != null
                    ? DeviceStateFixture(slot)
                    : (owner == null ? new CameraPreview.DeviceState() : owner.GetDeviceState(slot));
#else
                if (owner == null) return;
                CameraPreview.DeviceState device = owner.GetDeviceState(slot);
#endif
                if (!device.Available || string.IsNullOrEmpty(device.Id)) continue;
#if PANEL_HTTP_CHECKS
                bool sent = DisconnectFixture != null
                    ? DisconnectFixture(slot, device.Id, device.Session)
                    : (owner != null && owner.Disconnect(slot, device.Id, device.Session));
#else
                bool sent = owner.Disconnect(slot, device.Id, device.Session);
#endif
                if (sent)
                {
                    if (slot == 1) waitSlot1 = true;
                    else waitSlot2 = true;
                }
            }
            catch (Exception ex) { Trace.TraceWarning(ex.Message); }
        }
        if (!waitSlot1 && !waitSlot2) return;
        var wait = Stopwatch.StartNew();
        while (wait.ElapsedMilliseconds < ExitDisconnectTimeoutMs)
        {
            bool occupied = false;
            try
            {
                occupied = (waitSlot1 && IsExitSlotOccupied(1)) || (waitSlot2 && IsExitSlotOccupied(2));
            }
            catch (Exception ex) { Trace.TraceWarning(ex.Message); }
            if (!occupied) break;
            Thread.Sleep(50);
        }
    }

    private void StopSecondaryDisplayOnExit()
    {
        try
        {
#if PANEL_HTTP_CHECKS
            bool hasRuntime = HasSecondaryRuntimeFixture != null
                ? HasSecondaryRuntimeFixture()
                : File.Exists(Path.Combine(SecondaryRuntimeDirectory, "runtime.json"));
            SecondaryRuntime parsedRuntime = SecondaryAudioEndpointFixture == null && hasRuntime ? ReadSecondaryRuntime() : null;
            string audioEndpoint = SecondaryAudioEndpointFixture != null
                ? SecondaryAudioEndpointFixture()
                : (parsedRuntime == null ? null : parsedRuntime.audioEndpoint);
            bool hasIdentity = HasPrimaryIdentityFixture != null
                ? HasPrimaryIdentityFixture()
                : HasPrimaryIdentityRecovery(AudioCaptureData);
#else
            bool hasRuntime = File.Exists(Path.Combine(SecondaryRuntimeDirectory, "runtime.json"));
            var runtime = hasRuntime ? ReadSecondaryRuntime() : null;
            string audioEndpoint = runtime == null ? null : runtime.audioEndpoint;
            bool hasIdentity = HasPrimaryIdentityRecovery(AudioCaptureData);
#endif
            if (!hasRuntime && !hasIdentity) return;
            using (var current = Process.GetCurrentProcess())
            {
                string ownerArgs = " -IdentityOwnerPid " + current.Id +
                    " -IdentityOwnerStarted " + current.StartTime.ToUniversalTime().Ticks;
                if (hasRuntime && !string.IsNullOrEmpty(audioEndpoint))
                {
                    RunExitSecondaryScript("-StopCaptureOnExit -KeepDisplay" + ownerArgs);
                    return;
                }
                if (hasRuntime)
                    RunExitSecondaryScript("-Stop -KeepDisplay");
                if (hasIdentity)
                    RunExitSecondaryScript("-StopCaptureOnExit -KeepDisplay" + ownerArgs);
            }
        }
        catch (Exception ex) { Trace.TraceWarning(ex.Message); }
    }

    public void Dispose()
    {
        closing = true;
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        if (topologyRecovery != null) topologyRecovery.Dispose();
        if (releaseUpdate != null) releaseUpdate.Dispose();
        if (panelPageLock != null) lock (panelPageLock) Monitor.PulseAll(panelPageLock);
        if (identityCancellation != null) identityCancellation.Set();
        DisconnectActiveSlotsOnExit();
        bool enteredConnect = connectLifecycle != null && Monitor.TryEnter(connectLifecycle, ExitLockTimeoutMs);
        try
        {
            StopSecondaryDisplayOnExit();
            try
            {
                int removed = enteredConnect && displayLifecycle != null
                    ? CleanOrphanedDisplays(true)
                    : -1;
                if (removed < 0 && !enteredConnect)
                    InvokeRemoveOrphanedTargets(null, () => false, ScreenArrangement.PrepareWindowRecovery, null);
                DisableMttAdapterIfIdle();
            }
            catch (Exception ex) { Trace.TraceWarning(ex.Message); }
        }
        finally
        {
            if (enteredConnect) Monitor.Exit(connectLifecycle);
        }
        if (identityCancellation != null) identityCancellation.Dispose();
        bool enteredDisplay = displayLifecycle != null && Monitor.TryEnter(displayLifecycle, ExitLockTimeoutMs);
        try
        {
            if (displayTimer != null) displayTimer.Dispose();
            bool enteredAudio = audioFollowLock != null && Monitor.TryEnter(audioFollowLock, ExitLockTimeoutMs);
            try { if (audioFollow != null) audioFollow.Restore(); }
            catch (Exception ex) { Trace.TraceWarning(ex.Message); }
            finally { if (enteredAudio) Monitor.Exit(audioFollowLock); }
        }
        finally
        {
            if (enteredDisplay) Monitor.Exit(displayLifecycle);
        }
        if (moveHook != IntPtr.Zero) UnhookWinEvent(moveHook);
        if (locationHook != IntPtr.Zero) UnhookWinEvent(locationHook);
        if (audioWindowRefresh != null) audioWindowRefresh.Dispose();
        if (lease != null) lease.Dispose();
        if (tray != null)
        {
            tray.Visible = false;
            if (tray.ContextMenuStrip != null) tray.ContextMenuStrip.Dispose();
            tray.Dispose();
        }
        if (trayIcon != null) trayIcon.Dispose();
        if (server != null)
        {
            try { server.Close(); }
            catch (ObjectDisposedException) { }
        }
    }
}


