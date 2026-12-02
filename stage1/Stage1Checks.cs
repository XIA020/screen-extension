using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading;
using TabletDisplay;

internal static class Stage1Checks
{
    private const string Endpoint = "{0.0.0.00000000}.{01234567-89ab-cdef-0123-456789abcdef}";
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private static void Require(bool passed, string invariant)
    {
        if (!passed) throw new InvalidOperationException(invariant);
        Console.WriteLine("PASS " + invariant);
    }

    private static double Measure(string name, Action action)
    {
        var watch = Stopwatch.StartNew();
        action();
        double milliseconds = watch.Elapsed.TotalMilliseconds;
        Console.WriteLine("{0}: {1:F2} ms", name, milliseconds);
        return milliseconds;
    }

    private static FieldInfo PanelField(string name)
    {
        return typeof(ControlPanel).GetField(name, Private);
    }

    private static ControlPanel PanelFixture(string directory)
    {
        var panel = (ControlPanel)FormatterServices.GetUninitializedObject(typeof(ControlPanel));
        var audioLock = PanelField("audioFollowLock");
        if (audioLock != null) audioLock.SetValue(panel, new object());
        PanelField("panelPageLock").SetValue(panel, new object());
        PanelField("panelAge").SetValue(panel, Stopwatch.StartNew());
        var heartbeat = PanelField("panelHeartbeatPath");
        if (heartbeat != null) heartbeat.SetValue(panel, Path.Combine(directory, "heartbeat"));
        return panel;
    }

    private static ManualResetEvent dispatchEntered;

    internal static bool HandleDispatchFixture(HttpListenerContext context)
    {
        if (dispatchEntered == null) return false;
        using (var response = context.Response)
        {
            if (context.Request.Url.AbsolutePath == "/audio-mode")
            {
                dispatchEntered.Set();
                Thread.Sleep(250);
            }
            response.StatusCode = 204;
        }
        return true;
    }

    private static void Request(string url)
    {
        var request = (HttpWebRequest)WebRequest.Create(url);
        request.Proxy = null;
        request.Timeout = request.ReadWriteTimeout = 5000;
        using (var response = (HttpWebResponse)request.GetResponse())
            if (response.StatusCode != HttpStatusCode.NoContent)
                throw new InvalidOperationException("Dispatch fixture unexpected response");
    }

    private static void ListenDispatch(string directory)
    {
        var panel = PanelFixture(directory);
        int port = AvailablePort();
        var url = "http://127.0.0.1:" + port + "/";
        using (dispatchEntered = new ManualResetEvent(false))
        using (var server = new HttpListener())
        {
            server.Prefixes.Add(url);
            server.Start();
            PanelField("server").SetValue(panel, server);
            var listen = new Thread(() => typeof(ControlPanel).GetMethod("Listen", Private).Invoke(panel, null));
            listen.IsBackground = true;
            listen.Start();
            var audio = System.Threading.Tasks.Task.Run(() => Request(url + "audio-mode"));
            if (!dispatchEntered.WaitOne(5000)) throw new TimeoutException("Audio fixture did not enter");
            double wait = Measure("HTTP /state behind 250 ms audio handler", () => Request(url + "state"));
            if (PanelField("panelHeartbeatPath") != null) Require(wait < 200, "slow audio GET does not block the state handler");
            audio.Wait();
            server.Stop();
            Require(listen.Join(3000), "isolated Listen loop terminates");
        }
        dispatchEntered = null;
    }

    private static int AvailablePort()
    {
        var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        int port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();
        return port;
    }

    private static int browserLaunches;

    internal static void OpenBrowserFixture(string destination)
    {
        if (!destination.EndsWith("#devices") && !destination.EndsWith("#paired-devices"))
            throw new InvalidOperationException("unexpected browser destination");
        Interlocked.Increment(ref browserLaunches);
    }

    private static void Browser(string directory)
    {
        var panel = PanelFixture(directory);
        var heartbeatPath = PanelField("panelHeartbeatPath");
        if (heartbeatPath != null)
        {
            var stale = (string)heartbeatPath.GetValue(panel);
            if (File.Exists(stale)) File.Delete(stale);
        }
        double cold = Measure("Cold Open to fixture browser dispatch", () => {
            panel.Open("#devices");
            panel.Open("#devices");
            Require(SpinWait.SpinUntil(() => Volatile.Read(ref browserLaunches) == 1, 6000),
                "cold Open reaches browser dispatch");
        });
        if (heartbeatPath != null) Require(cold < 500, "normal cold Open skips the restart grace period");
        panel.Open("#devices");
        Require(!(bool)PanelField("panelOpenQueued").GetValue(panel), "cold Open coalesces repeated launches");

        panel = PanelFixture(directory);
        int port = AvailablePort();
        using (var listener = new HttpListener())
        {
            var url = "http://127.0.0.1:" + port + "/";
            listener.Prefixes.Add(url);
            Measure("Fixture HttpListener.Start", listener.Start);
            var watcher = new Thread(() =>
            {
                try
                {
                    using (var response = listener.GetContext().Response)
                        typeof(ControlPanel).GetMethod("WatchPanelPage", Private)
                            .Invoke(panel, new object[] { Guid.NewGuid().ToString("D"), response });
                }
                catch (Exception error) { Console.Error.WriteLine(error.GetType().Name); }
            });
            watcher.IsBackground = true;
            watcher.Start();
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.Proxy = null;
            request.Timeout = request.ReadWriteTimeout = 5000;
            using (var response = request.GetResponse())
            using (var reader = new StreamReader(response.GetResponseStream()))
            {
                string line;
                do { line = reader.ReadLine(); } while (line != null && !line.StartsWith("data:"));
                Require(line != null, "initial SSE heartbeat");
                double warm = Measure("Warm Open to SSE navigation", () => {
                    panel.Open("#devices");
                    do { line = reader.ReadLine(); } while (line != null && line != "data: #devices");
                    Require(line != null, "existing page receives navigation");
                });
                if (heartbeatPath != null) Require(warm < 200, "navigation signal wakes the waiting watcher");
                Require(!(bool)PanelField("panelOpenQueued").GetValue(panel) && Volatile.Read(ref browserLaunches) == 1,
                    "warm Open does not queue duplicate tab");
                PanelField("closing").SetValue(panel, true);
                lock (PanelField("panelPageLock").GetValue(panel))
                    Monitor.PulseAll(PanelField("panelPageLock").GetValue(panel));
            }
            Require(watcher.Join(3000), "SSE watcher stops");
        }
    }

    private sealed class Policy : AudioFollowDisplay.IAudioPolicy
    {
        internal readonly string[] Current = { "original-a", "original-b" };
        internal int Writes;
        public string Read(uint pid, int role) { return Current[role]; }
        public int Write(uint pid, int role, string endpoint)
        {
            Writes++;
            Current[role] = endpoint;
            return 0;
        }
        public void Dispose() { }
    }

    private static void AudioState(string directory)
    {
        var parent = new AudioFollowDisplay.AppProcess { Id = 1, Started = new DateTime(2026, 1, 1), Path = "app.exe", IsCurrent = () => true };
        parent.Screens.Add("display-two");
        var child = new AudioFollowDisplay.AppProcess { Id = 2, Started = parent.Started.AddSeconds(1), Path = parent.Path, IsCurrent = () => true };
        var reused = new AudioFollowDisplay.AppProcess { Id = 3, Started = parent.Started.AddSeconds(-1), Path = parent.Path, IsCurrent = () => true };
        AudioFollowDisplay.InheritWindowScreens(
            new Dictionary<uint, AudioFollowDisplay.AppProcess> { { 1, parent }, { 2, child }, { 3, reused } },
            new Dictionary<uint, uint> { { 2, 1 }, { 3, 1 } });
        Require(child.Screens.Count == 1 && reused.Screens.Count == 0, "child inherits only from an older process");

        var policy = new Policy();
        var rows = new Dictionary<string, List<AudioFollowDisplay.AppProcess>> {
            { parent.Path, new List<AudioFollowDisplay.AppProcess> { parent, child } }
        };
        var audio = new AudioFollowDisplay(Path.Combine(directory, "audio.json"), () => rows, () => policy, () => Endpoint);
        Measure("ConfigureLive durable flush", () => audio.ConfigureLive("device", 1, true));
        var route = typeof(AudioFollowDisplay).GetMethod("Route", Private);
        parent.IsCurrent = () => false;
        route.Invoke(audio, new object[] { "display-two", Endpoint });
        Require(policy.Writes == 0, "stale PID is rejected before policy writes");
        parent.IsCurrent = () => true;
        Measure("Fake-policy Route + durable journal", () => route.Invoke(audio, new object[] { "display-two", Endpoint }));
        Require(policy.Writes == 2 && audio.ActiveRouteCount == 1, "only application roles and recovery record updated");
        policy.Current[1] = "user-selected";
        audio.Restore();
        Require(policy.Current[0] == "original-a" && policy.Current[1] == "user-selected" &&
            audio.ActiveRouteCount == 0, "restores precisely and preserves external override");

        var obstruction = Path.Combine(directory, "not-directory");
        File.WriteAllText(obstruction, "");
        var blocked = new AudioFollowDisplay(Path.Combine(obstruction, "audio.json"), () => rows, () => policy, () => Endpoint);
        try { blocked.ConfigureLive("device", 1, true); }
        catch (IOException)
        {
            Require(!blocked.Enabled && !blocked.IsLiveSwitch, "ConfigureLive rolls back on durable write failure");
            return;
        }
        throw new InvalidOperationException("ConfigureLive did not report fixture failure");
    }

    private sealed class TlsFixture : IDisposable
    {
        private readonly string directory;
        private readonly Process process;
        internal int Status { set { File.WriteAllText(Path.Combine(directory, "status"), value.ToString()); } }
        internal int Connections { get { return int.Parse(File.ReadAllText(Path.Combine(directory, "connections"))); } }
        internal int Port { get; private set; }

        internal TlsFixture(string directory, string script)
        {
            this.directory = directory;
            Status = 200;
            process = Process.Start(new ProcessStartInfo("node.exe", Quote(script) + " " + Quote(directory)) {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                StandardOutputEncoding = new System.Text.UTF8Encoding(false)
            });
            var portLine = process.StandardOutput.ReadLine();
            int port;
            if (!int.TryParse(portLine, out port))
            {
                Dispose();
                throw new InvalidOperationException("TLS fixture did not report a loopback port");
            }
            Port = port;
        }

        private static string Quote(string value) { return "\"" + value + "\""; }

        public void Dispose()
        {
            using (process)
            {
                if (!process.HasExited) process.Kill();
                process.WaitForExit();
            }
        }
    }

    private static void Tls(string directory, string script)
    {
        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
        using (var server = new TlsFixture(directory, script))
        {
            string pinned = Path.Combine(directory, "active.pem");
            File.Copy(Path.Combine(directory, "fixture-a.pem"), pinned, true);
            var client = new LiveAudioHostClient();
            var endpoint = new LiveHostEndpoint { BasePort = server.Port - 1, CertificatePath = pinned, Authorization = "Basic Zml4dHVyZQ==" };
            Measure("TLS GET first", () => Require(client.QuerySessions(endpoint).Kind == LiveHostProbeKind.Ok, "pinned GET"));
            for (int i = 0; i < 5; i++)
                Measure("TLS GET warm", () => Require(client.QuerySessions(endpoint).Kind == LiveHostProbeKind.Ok, "warm pinned GET"));
            Measure("TLS POST", () => Require(client.SwitchSource(endpoint, 42, "both", null).Ok, "addressed pinned POST"));
            Console.WriteLine("TLS TCP connections for 7 requests: {0}", server.Connections);
            if (typeof(LiveAudioHostClient).GetMethod("ReadCertificatePin", Private) != null)
            {
                Require(server.Connections == 1, "same pin reuses one TLS connection");
                server.Status = 290;
                Require(!client.SwitchSource(endpoint, 42, "both", null).Ok, "mismatched success response session is rejected");
            }

            server.Status = 401;
            Require(client.QuerySessions(endpoint).Kind == LiveHostProbeKind.AuthRequired, "401 requires auth");
            Require(!client.SwitchSource(endpoint, 42, "both", null).Ok, "401 refuses POST");
            server.Status = 404;
            Require(!client.SwitchSource(endpoint, 42, "both", null).Ok, "missing session or route refuses POST");
            server.Status = 500;
            Require(client.QuerySessions(endpoint).Kind == LiveHostProbeKind.ProtocolError, "unexpected status fails closed");
            server.Status = 200;
            File.Copy(Path.Combine(directory, "fixture-b.pem"), pinned, true);
            File.SetLastWriteTimeUtc(pinned, DateTime.UtcNow.AddSeconds(-10));
            Require(client.QuerySessions(endpoint).Kind == LiveHostProbeKind.UnverifiedHost,
                "rotated pin refuses previous certificate even with warm connection");
        }
    }

    private sealed class Host : ILiveAudioHostClient
    {
        internal readonly List<string> Modes = new List<string>();
        internal LiveHostProbeKind QueryKind = LiveHostProbeKind.Ok;
        internal bool SwitchOk;
        internal int QueryCount;
        internal object DisplayLock;

        public LiveHostQueryResult QuerySessions(LiveHostEndpoint endpoint)
        {
            if (Monitor.IsEntered(DisplayLock)) throw new InvalidOperationException("query under display lock");
            QueryCount++;
            var reply = new LiveHostQueryResult { Kind = QueryKind };
            reply.Sessions.Add(new LiveAudioSessionInfo {
                SessionId = 42, State = "running", LiveSwitchEnabled = true, AudioActive = true, Mode = "both"
            });
            return reply;
        }

        public LiveAudioSwitchResult SwitchSource(LiveHostEndpoint endpoint, long sessionId, string mode, string sink)
        {
            if (Monitor.IsEntered(DisplayLock)) throw new InvalidOperationException("switch under display lock");
            if (sessionId != 42) throw new InvalidOperationException("unexpected fixture session");
            Modes.Add(mode);
            return new LiveAudioSwitchResult { Ok = SwitchOk, HttpStatus = SwitchOk ? 200 : 404,
                ErrorKind = SwitchOk ? LiveHostProbeKind.Ok : LiveHostProbeKind.LegacyHost };
        }
    }

    private static void Refuses(Action attempt, string invariant)
    {
        try { attempt(); }
        catch (TargetInvocationException error)
        {
            Require(error.InnerException is InvalidOperationException, invariant);
            return;
        }
        throw new InvalidOperationException(invariant);
    }

    private static void RecoveryGuard(string directory)
    {
        var guard = typeof(ControlPanel).GetMethod("HasPrimaryIdentityRecovery", BindingFlags.Static | BindingFlags.NonPublic);
        if (guard == null) return;
        var fixture = Path.Combine(directory, "identity-" + Guid.NewGuid().ToString("N"));
        Measure("Missing recovery directory guard", () => Require(!(bool)guard.Invoke(null, new object[] { fixture }),
            "no recovery child for missing directory"));
        Directory.CreateDirectory(Path.Combine(fixture, "primary-identity-invalid"));
        Require(!(bool)guard.Invoke(null, new object[] { fixture }), "unrelated identity directory does not start recovery");
        Directory.CreateDirectory(Path.Combine(fixture, "primary-identity-" + Guid.NewGuid().ToString("N")));
        Require((bool)guard.Invoke(null, new object[] { fixture }), "residual identity still triggers startup recovery");
    }

    private static void LiveAudioFlow(string directory)
    {
        var panel = PanelFixture(directory);
        var camera = (CameraPreview)FormatterServices.GetUninitializedObject(typeof(CameraPreview));
        typeof(CameraPreview).GetField("controlLock", Private).SetValue(camera, new object());
        var sessionType = typeof(CameraPreview).GetNestedType("ControlSession", BindingFlags.NonPublic);
        var session = Activator.CreateInstance(sessionType, true);
        var sessions = Array.CreateInstance(sessionType, 2);
        sessions.SetValue(session, 0);
        typeof(CameraPreview).GetField("sessions", Private).SetValue(camera, sessions);
        string id = Guid.NewGuid().ToString("D");
        sessionType.GetField("Id").SetValue(session, id);
        sessionType.GetField("Remote").SetValue(session, true);
        sessionType.GetField("Audio").SetValue(session, true);
        sessionType.GetField("SavedAudio").SetValue(session, true);
        PanelField("owner").SetValue(panel, camera);
        var host = new Host { DisplayLock = new object() };
        PanelField("displayLifecycle").SetValue(panel, host.DisplayLock);
        PanelField("liveAudioClient").SetValue(panel, host);
        var slots = PanelField("liveSlotStates");
        slots.SetValue(panel, Array.CreateInstance(slots.FieldType.GetElementType(), 2));
        var known = PanelField("knownLiveSessions");
        known.SetValue(panel, Activator.CreateInstance(known.FieldType));
        string profile = Path.Combine(directory, "managed.json");
        File.WriteAllText(profile, "{\"sunshineCertificate\":\"fixture\"}");

        string audioDirectory = Path.Combine(directory, "failed-save-fixture");
        string audioFile = Path.Combine(audioDirectory, "settings.json");
        if (File.Exists(audioDirectory)) File.Delete(audioDirectory);
        var audio = new AudioFollowDisplay(audioFile, () => new Dictionary<string, List<AudioFollowDisplay.AppProcess>>(),
            () => new Policy(), () => Endpoint);
        audio.ConfigureLive(id, 1, true);
        PanelField("audioFollow").SetValue(panel, audio);

        var probe = typeof(ControlPanel).GetMethod("ProbeSlotLiveAudio", Private);
        var live = typeof(ControlPanel).GetMethod("TryChangeLiveAudioMode", Private);
        var device = camera.GetDeviceState(1);
        var arguments = new object[] { 1, id, "host", device, null, null };
        probe.Invoke(panel, new object[] { 1, device, true });
        host.QueryKind = LiveHostProbeKind.LegacyHost;
        Refuses(() => live.Invoke(panel, arguments), "cached live POST failure refuses automatic reconnect");
        Require(host.QueryCount == 2 && host.Modes.Count == 1, "cached positive skips the initial GET and POST failure immediately probes");
        Refuses(() => live.Invoke(panel, arguments), "known live control session rejects later legacy response");
        Require(host.Modes.Count == 1, "legacy response causes no second POST");

        host.QueryKind = LiveHostProbeKind.Ok;
        host.SwitchOk = true;
        File.Delete(audioFile);
        Directory.Delete(audioDirectory);
        File.WriteAllText(audioDirectory, "");
        Refuses(() => live.Invoke(panel, arguments), "live settings failure reports unsuccessful action");
        Require(audio.AppliesTo(id) && host.Modes.Count == 3 && host.Modes[1] == "host" && host.Modes[2] == "both",
            "live settings failure preserves config and restores previous host mode outside display lock");
    }

#if STAGE3E_FIXTURE
    private static ManualResetEvent cleanupEntered, cleanupRelease;
    internal static bool CleanupFixtureActive { get { return cleanupEntered != null; } }

    internal static void SlowCleanupFixture()
    {
        cleanupEntered.Set();
        if (!cleanupRelease.WaitOne(5000)) throw new TimeoutException("Cleanup fixture timed out");
    }

    private static void IdleCleanupAndDrag(string directory)
    {
        var panel = PanelFixture(directory);
        var displayLock = new object();
        PanelField("displayLifecycle").SetValue(panel, displayLock);
        PanelField("connectLifecycle").SetValue(panel, new object());
        PanelField("idleDisplayRetries").SetValue(panel, new[] { new ControlPanel.IdleDisplayRetry(), new ControlPanel.IdleDisplayRetry() });
        PanelField("token").SetValue(panel, "fixture");
        var camera = (CameraPreview)FormatterServices.GetUninitializedObject(typeof(CameraPreview));
        typeof(CameraPreview).GetField("controlLock", Private).SetValue(camera, new object());
        var sessionType = typeof(CameraPreview).GetNestedType("ControlSession", BindingFlags.NonPublic);
        typeof(CameraPreview).GetField("sessions", Private).SetValue(camera, Array.CreateInstance(sessionType, 2));
        PanelField("owner").SetValue(panel, camera);
        PanelField("nearby").SetValue(panel, new NearbyDevices());
        var app = new AudioFollowDisplay.AppProcess { Id = 1, Started = DateTime.UtcNow, Path = "drag.exe", IsCurrent = () => true };
        var rows = new Dictionary<string, List<AudioFollowDisplay.AppProcess>> {
            { app.Path, new List<AudioFollowDisplay.AppProcess> { app } }
        };
        var policy = new Policy();
        // The simulated process and endpoint policy are new for each run.
        string journal = Path.Combine(directory, "drag-" + Guid.NewGuid().ToString("N") + ".json");
        var audio = new AudioFollowDisplay(journal, () => rows, () => policy, () => Endpoint);
        audio.ConfigureLive("device", 2, true);
        PanelField("audioFollow").SetValue(panel, audio);

        var retry = new ControlPanel.IdleDisplayRetry();
        DateTime now = DateTime.UtcNow;
        Require(!retry.IsDue(now) && retry.IsDue(now.AddSeconds(8)), "idle cleanup starts only after eight seconds");
        DateTime completed = now.AddSeconds(16);
        foreach (int seconds in new[] { 30, 60, 120, 240, 300, 300 })
        {
            retry.Complete(completed, false);
            if (retry.IsDue(completed.AddSeconds(seconds - 1)) || !retry.IsDue(completed.AddSeconds(seconds)))
                throw new InvalidOperationException("Idle cleanup skipped exponential backoff");
            completed = completed.AddSeconds(seconds);
        }
        Require(true, "failed cleanup backs off from completion, caps at 300 s and does not reenter at 8 s");
        retry.Reset();
        Require(!retry.IsDue(completed) && retry.IsDue(completed.AddSeconds(8)), "an occupied slot resets its failure backoff");

        var clean = typeof(ControlPanel).GetMethod("CleanIdleDisplay", Private);
        var update = typeof(ControlPanel).GetMethod("UpdateAudioFollow", Private);
        int port = AvailablePort();
        string url = "http://127.0.0.1:" + port + "/";
        using (cleanupEntered = new ManualResetEvent(false))
        using (cleanupRelease = new ManualResetEvent(false))
        using (var routed = new ManualResetEvent(false))
        using (var listener = new HttpListener())
        using (var refresh = new ControlPanel.AudioRefreshScheduler(() => {
            update.Invoke(panel, null);
            routed.Set();
        }))
        {
            listener.Prefixes.Add(url);
            listener.Start();
            PanelField("server").SetValue(panel, listener);
            var listen = new Thread(() => typeof(ControlPanel).GetMethod("Listen", Private).Invoke(panel, null)) { IsBackground = true };
            listen.Start();
            var cleanup = System.Threading.Tasks.Task.Run(() => clean.Invoke(panel, new object[] { 2 }));
            try
            {
                if (!cleanupEntered.WaitOne(3000)) throw new TimeoutException("Slow cleanup did not enter");
                var request = (HttpWebRequest)WebRequest.Create(url + "audio-mode?key=fixture");
                request.Proxy = null;
                request.Timeout = 2000;
                using (var response = (HttpWebResponse)request.GetResponse())
                    Require(response.StatusCode == HttpStatusCode.OK && !cleanup.IsCompleted,
                        "production GET /audio-mode returns HTTP 200 during slow cleanup");
                Require(ControlPanel.AudioWindowDelay(0x000b) <= 50 && ControlPanel.AudioWindowDelay(0x800b) == 150,
                    "move end schedules in at most 50 ms and location changes debounce at 150 ms");
                app.Screens.Add("display-two");
                double elapsed = Measure("Drag end to application policy write during slow cleanup", () => {
                    refresh.Schedule(ControlPanel.AudioWindowDelay(0x000b));
                    if (!routed.WaitOne(1500)) throw new TimeoutException("Route refresh did not finish");
                });
                Require(elapsed < 100 && policy.Writes == 2 && !cleanup.IsCompleted,
                    "window movement runs UpdateAudioFollow and writes only the app roles in under 100 ms during cleanup");
            }
            finally
            {
                cleanupRelease.Set();
                cleanup.Wait();
                listener.Stop();
                listen.Join(3000);
            }
        }
        cleanupEntered = cleanupRelease = null;

        int runs = 0;
        using (var started = new ManualResetEvent(false))
        using (var finish = new ManualResetEvent(false))
        using (var repeated = new ManualResetEvent(false))
        using (var refresh = new ControlPanel.AudioRefreshScheduler(() => {
            if (Interlocked.Increment(ref runs) == 1)
            {
                started.Set();
                finish.WaitOne(2000);
            }
            else repeated.Set();
        }))
        {
            refresh.Schedule(0);
            if (!started.WaitOne(2000)) throw new TimeoutException("First refresh did not start");
            refresh.Schedule(ControlPanel.AudioWindowDelay(0x800b));
            refresh.Schedule(ControlPanel.AudioWindowDelay(0x000b));
            bool singleFlight = runs == 1;
            finish.Set();
            Require(singleFlight && repeated.WaitOne(1000) && runs == 2,
                "window changes during an in-flight route coalesce into one pending refresh");
        }
    }

#endif

    private static int Main(string[] args)
    {
        try
        {
            Browser(args[0]);
            RecoveryGuard(args[0]);
            ListenDispatch(args[0]);
            AudioState(args[0]);
            Tls(args[0], args[1]);
            if (args[2] == "after")
            {
                LiveAudioFlow(args[0]);
#if STAGE3E_FIXTURE
                IdleCleanupAndDrag(args[0]);
#endif
            }
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.GetType().Name + ": " + error.Message);
            return 1;
        }
    }
}
