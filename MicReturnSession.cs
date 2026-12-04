using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

internal sealed class MicReturnSession : IDisposable
{
    internal const int Magic = 0x54444D31; // "TDM1"
    internal const byte WireVersion = 1;
    internal const byte FormatPcm48kMono16 = 1;
    internal const byte FrameDurationMs = 10;
    internal const int AudioPayloadBytes = 960;
    internal const int AuthPayloadBytes = 16;
    internal const int ReadyPayloadBytes = 3;
    internal const int HeaderBytes = 7;

    internal const byte FrameAuth = 1;
    internal const byte FrameReady = 2;
    internal const byte FrameAudio = 3;
    internal const byte FrameStop = 4;
    internal const byte FramePing = 5;
    internal const byte FramePong = 6;

    private const int MaxConcurrentHandshakes = 4;
    private const int MaxAttemptsPerWindow = 12;
    private const int HandshakeWindowSeconds = 10;
    private const int TokenLifetimeSeconds = 90;

    internal sealed class SavedPreferences
    {
        public string PreferredEndpointPairId { get; set; }
        public string PreferredSourceDeviceId { get; set; }
        public int PreferredSlot { get; set; }
        public double GainDb { get; set; }
    }

    internal sealed class OutputProbe
    {
        public bool FormatVerified;
        public string ErrorCode;
    }

    internal interface IOutputSink : IDisposable
    {
        void EnqueuePcm16Mono(byte[] frameBytes);
        void SetGainDb(double gainDb);
        void ClearQueue();
        void Stop();
        void ReadStats(out long framesDropped, out long underruns, out int queueMs, out string lastErrorCode);
    }

    internal sealed class PrepareResult
    {
        public bool Accepted;
        public string ErrorCode;
        public string Message;
        public byte[] CertFingerprint128;
        public byte[] Token128;
        public int Slot;
        public AudioDefaultEndpoints.VirtualMicPair Pair;
    }

    private sealed class PendingAuthorization
    {
        public int Slot;
        public string DeviceId;
        public byte[] Token;
        public DateTime ExpiresUtc;
        public AudioDefaultEndpoints.VirtualMicPair Pair;
        public bool Consumed;
    }

    private readonly object sync = new object();
    private readonly MicAddonManager addonManager;
    private readonly string dataDirectory;
    private readonly Func<AudioDefaultEndpoints.Endpoint[]> readEndpoints;
    private readonly Func<string[]> readDefaults;
    private readonly Func<string[]> readFollowReserved;
    private readonly Func<AudioDefaultEndpoints.VirtualMicPair, OutputProbe> probeOutput;
    private readonly Func<AudioDefaultEndpoints.VirtualMicPair, double, Action<string>, IOutputSink> openOutput;
    private readonly Action<int> sendRemoteStop;
    private readonly Func<X509Certificate2> certificateFactory;

    private readonly Queue<DateTime> handshakeAttempts = new Queue<DateTime>();
    private int activeHandshakes;

    private X509Certificate2 serverCertificate;
    private byte[] serverFingerprint128;
    private SavedPreferences preferences = new SavedPreferences();
    private PendingAuthorization pendingAuth;
    private TcpClient activeClient;
    private SslStream activeSsl;
    private IOutputSink activeSink;

    private string sessionState = "off"; // off, waiting, active, muted, error
    private int activeSlot;
    private string activeDeviceId;
    private AudioDefaultEndpoints.VirtualMicPair activePair;
    private bool formatVerified;
    private bool defaultRenderConflict;
    private bool followConflict;
    private long framesReceived;
    private long framesDropped;
    private long underruns;
    private int queueMs;
    private string lastErrorCode;
    private string statusMessage = "麦克风已关闭";
    private volatile bool disposed;

    internal MicReturnSession(
        MicAddonManager addonManager,
        Func<string[]> readFollowReserved,
        Action<int> sendRemoteStop)
        : this(
            addonManager,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TabletDisplay"),
            AudioDefaultEndpoints.ActiveEndpoints,
            AudioDefaultEndpoints.Read,
            readFollowReserved,
            null,
            null,
            sendRemoteStop,
            null)
    {
    }

    internal MicReturnSession(
        MicAddonManager addonManager,
        string dataDirectory,
        Func<AudioDefaultEndpoints.Endpoint[]> readEndpoints,
        Func<string[]> readDefaults,
        Func<string[]> readFollowReserved,
        Func<AudioDefaultEndpoints.VirtualMicPair, OutputProbe> probeOutput,
        Func<AudioDefaultEndpoints.VirtualMicPair, double, Action<string>, IOutputSink> openOutput,
        Action<int> sendRemoteStop,
        Func<X509Certificate2> certificateFactory)
    {
        this.addonManager = addonManager;
        this.dataDirectory = dataDirectory;
        this.readEndpoints = readEndpoints ?? AudioDefaultEndpoints.ActiveEndpoints;
        this.readDefaults = readDefaults ?? AudioDefaultEndpoints.Read;
        this.readFollowReserved = readFollowReserved ?? (() => new string[0]);
        this.probeOutput = probeOutput ?? DefaultProbeOutput;
        this.openOutput = openOutput ?? DefaultOpenOutput;
        this.sendRemoteStop = sendRemoteStop;
        this.certificateFactory = certificateFactory;
        LoadPreferences();
    }

    internal bool IsBusyOrActive
    {
        get
        {
            lock (sync)
                return sessionState == "waiting" || sessionState == "active" || activeSink != null || activeClient != null;
        }
    }

    internal string SessionState
    {
        get { lock (sync) return sessionState; }
    }

    internal string LastErrorCode
    {
        get { lock (sync) return lastErrorCode; }
    }

    internal double GainDb
    {
        get { lock (sync) return preferences.GainDb; }
    }

    internal SavedPreferences GetPreferencesSnapshot()
    {
        lock (sync)
        {
            return new SavedPreferences
            {
                PreferredEndpointPairId = preferences.PreferredEndpointPairId,
                PreferredSourceDeviceId = preferences.PreferredSourceDeviceId,
                PreferredSlot = preferences.PreferredSlot,
                GainDb = preferences.GainDb
            };
        }
    }

    private string SettingsPath
    {
        get { return Path.Combine(dataDirectory, "mic-addon-settings.json"); }
    }

    private string IdentityPath
    {
        get { return Path.Combine(dataDirectory, "mic-tls-identity.dpapi"); }
    }

    private void LoadPreferences()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return;
            var loaded = new JavaScriptSerializer().Deserialize<SavedPreferences>(File.ReadAllText(SettingsPath, Encoding.UTF8));
            if (loaded != null)
            {
                loaded.GainDb = ClampGain(loaded.GainDb);
                if (loaded.PreferredSlot != 0 && loaded.PreferredSlot != 1 && loaded.PreferredSlot != 2)
                    loaded.PreferredSlot = 0;
                preferences = loaded;
            }
        }
        catch (Exception)
        {
            preferences = new SavedPreferences();
        }
    }

    private void SavePreferences()
    {
        try
        {
            Directory.CreateDirectory(dataDirectory);
            string pending = SettingsPath + ".pending";
            byte[] content = new UTF8Encoding(false).GetBytes(new JavaScriptSerializer().Serialize(preferences));
            using (var stream = new FileStream(pending, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(content, 0, content.Length);
                stream.Flush(true);
            }
            if (File.Exists(SettingsPath)) File.Replace(pending, SettingsPath, null);
            else File.Move(pending, SettingsPath);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal void SelectPreferences(int? preferredSlot, string preferredSourceDeviceId, string preferredEndpointPairId)
    {
        lock (sync)
        {
            if (preferredSlot.HasValue && (preferredSlot.Value == 0 || preferredSlot.Value == 1 || preferredSlot.Value == 2))
                preferences.PreferredSlot = preferredSlot.Value;
            if (preferredSourceDeviceId != null)
                preferences.PreferredSourceDeviceId = preferredSourceDeviceId.Trim();
            if (preferredEndpointPairId != null)
                preferences.PreferredEndpointPairId = preferredEndpointPairId.Trim();
            SavePreferences();
        }
    }

    internal void SetGainDb(double value)
    {
        double clamped = ClampGain(value);
        IOutputSink sink;
        lock (sync)
        {
            preferences.GainDb = clamped;
            SavePreferences();
            sink = activeSink;
        }
        if (sink != null)
        {
            try { sink.SetGainDb(clamped); }
            catch (Exception) { }
        }
    }

    private static double ClampGain(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) return 0.0;
        if (value < -12.0) return -12.0;
        if (value > 12.0) return 12.0;
        return Math.Round(value, 1);
    }

    internal AudioDefaultEndpoints.VirtualMicEvaluation EvaluateEndpoints(string overridePairId = null)
    {
        try
        {
            var endpoints = readEndpoints();
            var defaults = readDefaults();
            var reserved = readFollowReserved();
            string preferred;
            lock (sync) preferred = !string.IsNullOrWhiteSpace(overridePairId) ? overridePairId : preferences.PreferredEndpointPairId;
            return AudioDefaultEndpoints.EvaluateVirtualMicPairs(endpoints, defaults, reserved, null, preferred);
        }
        catch (Exception)
        {
            return new AudioDefaultEndpoints.VirtualMicEvaluation(new AudioDefaultEndpoints.VirtualMicPair[0], null, false, false, "device_invalidated");
        }
    }

    internal PrepareResult PrepareSession(
        int slot,
        string deviceId,
        string requestedPairId,
        Func<byte[], byte[], bool> notifyConnectedDevice)
    {
        if (slot != 1 && slot != 2)
            return Reject("protocol_unsupported", "无效的扩展设备槽位。");

        if (addonManager != null && !addonManager.Ready && probeOutput == DefaultProbeOutput)
            return Reject("driver_missing", "尚未安装麦克风插件，请先安装。");

        var eval = EvaluateEndpoints(requestedPairId);
        lock (sync)
        {
            defaultRenderConflict = eval.DefaultRenderConflict;
            followConflict = eval.FollowConflict;
        }
        if (eval.Selected == null || !eval.Selected.Usable || eval.ErrorCode != null)
        {
            string code = eval.ErrorCode ?? "driver_missing";
            string msg = code == "driver_missing"
                ? "未检测到独立虚拟麦克风设备（请安装 Steam Streaming Microphone 或独立 VB-Audio Cable A/B）。"
                : eval.DefaultRenderConflict
                    ? "所选虚拟麦克风播放端正被设为系统默认播放设备，已拒绝写入以防回声。"
                    : "所选虚拟麦克风与声音跟随通道冲突，已拒绝启用以防串音与回声。";
            SetFailure(code, msg, false);
            return Reject(code, msg);
        }

        var probe = probeOutput(eval.Selected);
        if (probe == null || !probe.FormatVerified)
        {
            string code = probe == null || string.IsNullOrWhiteSpace(probe.ErrorCode) ? "format_mismatch" : probe.ErrorCode;
            string msg = code == "route_conflict"
                ? "检测到其他程序正在向该虚拟麦克风写入音频，已拒绝启用。"
                : code == "device_invalidated"
                    ? "虚拟麦克风设备不可用或已断开，请重新检测。"
                    : "虚拟麦克风两端格式未对齐（Steam 虚拟麦克风需播放与录音端均为 48kHz 双声道），已拒绝启用。";
            SetFailure(code, msg, false);
            return Reject(code, msg);
        }

        // Stop any previous session before arming a new one.
        StopSession(true, false);

        EnsureCertificate();
        var token = new byte[AuthPayloadBytes];
        using (var rng = new RNGCryptoServiceProvider()) rng.GetBytes(token);

        var certFpCopy = new byte[16];
        Buffer.BlockCopy(serverFingerprint128, 0, certFpCopy, 0, 16);
        var tokenCopy = new byte[AuthPayloadBytes];
        Buffer.BlockCopy(token, 0, tokenCopy, 0, AuthPayloadBytes);

        lock (sync)
        {
            pendingAuth = new PendingAuthorization
            {
                Slot = slot,
                DeviceId = deviceId,
                Token = token,
                ExpiresUtc = DateTime.UtcNow.AddSeconds(TokenLifetimeSeconds),
                Pair = eval.Selected,
                Consumed = false
            };
            activeSlot = slot;
            activeDeviceId = deviceId;
            activePair = eval.Selected;
            formatVerified = true;
            defaultRenderConflict = false;
            followConflict = false;
            framesReceived = 0;
            framesDropped = 0;
            underruns = 0;
            queueMs = 0;
            lastErrorCode = null;
            sessionState = "waiting";
            statusMessage = "等待扩展设备确认麦克风授权…";
            if (!string.IsNullOrWhiteSpace(requestedPairId))
                preferences.PreferredEndpointPairId = eval.Selected.PairId;
            preferences.PreferredSlot = slot;
            if (!string.IsNullOrWhiteSpace(deviceId))
                preferences.PreferredSourceDeviceId = deviceId;
            SavePreferences();
        }

        if (notifyConnectedDevice != null && !notifyConnectedDevice(certFpCopy, tokenCopy))
        {
            StopSession(false, false);
            SetFailure("protocol_unsupported", "已连接设备不支持免配对码麦克风授权，请更新安卓端屏幕扩展应用。", true);
            return Reject("protocol_unsupported", "已连接设备不支持免配对码麦克风授权，请更新安卓端屏幕扩展应用。");
        }

        return new PrepareResult
        {
            Accepted = true,
            Slot = slot,
            Pair = eval.Selected,
            CertFingerprint128 = certFpCopy,
            Token128 = tokenCopy,
            Message = "已在扩展设备弹出麦克风确认请求，请在设备上点「允许」。"
        };
    }

    internal void HandleIncomingClient(TcpClient client)
    {
        if (client == null) return;
        if (disposed || (addonManager != null && !addonManager.Ready && openOutput == DefaultOpenOutput))
        {
            SafeClose(client);
            return;
        }

        lock (sync)
        {
            if (pendingAuth == null || pendingAuth.Consumed || DateTime.UtcNow > pendingAuth.ExpiresUtc || sessionState != "waiting")
            {
                SafeClose(client);
                return;
            }
            DateTime cutoff = DateTime.UtcNow.AddSeconds(-HandshakeWindowSeconds);
            while (handshakeAttempts.Count > 0 && handshakeAttempts.Peek() < cutoff)
                handshakeAttempts.Dequeue();
            if (handshakeAttempts.Count >= MaxAttemptsPerWindow)
            {
                SafeClose(client);
                return;
            }
            handshakeAttempts.Enqueue(DateTime.UtcNow);
        }

        if (Interlocked.Increment(ref activeHandshakes) > MaxConcurrentHandshakes)
        {
            Interlocked.Decrement(ref activeHandshakes);
            SafeClose(client);
            return;
        }

        SslStream ssl = null;
        IOutputSink sink = null;
        bool handshakeDecremented = false;
        bool becameActive = false;

        try
        {
            client.NoDelay = true;
            client.ReceiveTimeout = 3000;
            client.SendTimeout = 1000;

            EnsureCertificate();
            ssl = new SslStream(client.GetStream(), false);
            ssl.AuthenticateAsServer(serverCertificate, false, SslProtocols.Tls12, false);

            var scratch = new byte[HeaderBytes + AudioPayloadBytes];
            byte frameType;
            int payloadLen;
            uint seq;
            if (!ReadFrame(ssl, scratch, out frameType, out payloadLen, out seq))
            {
                RecordAuthRejection("protocol_unsupported");
                return;
            }

            if (frameType != FrameAuth || payloadLen != AuthPayloadBytes || seq != 0)
            {
                RecordAuthRejection(frameType == FrameAuth ? "auth_rejected" : "protocol_unsupported");
                return;
            }

            AudioDefaultEndpoints.VirtualMicPair authorizedPair = null;
            double initialGain = 0.0;
            lock (sync)
            {
                if (pendingAuth == null || pendingAuth.Consumed || DateTime.UtcNow > pendingAuth.ExpiresUtc ||
                    !ConstantTimeEquals(pendingAuth.Token, scratch, HeaderBytes, AuthPayloadBytes))
                {
                    lastErrorCode = "auth_rejected";
                    return;
                }
                pendingAuth.Consumed = true;
                Array.Clear(pendingAuth.Token, 0, pendingAuth.Token.Length);
                authorizedPair = pendingAuth.Pair;
                initialGain = preferences.GainDb;
            }

            Interlocked.Decrement(ref activeHandshakes);
            handshakeDecremented = true;

            // Re-validate endpoint right before opening WASAPI output.
            var recheck = EvaluateEndpoints(authorizedPair.PairId);
            if (recheck.Selected == null || !recheck.Selected.Usable ||
                !string.Equals(recheck.Selected.RenderEndpointId, authorizedPair.RenderEndpointId, StringComparison.OrdinalIgnoreCase))
            {
                SetFailure("route_conflict", "启动输出前虚拟麦克风状态发生变化，已中止采集。", false);
                return;
            }

            sink = openOutput(authorizedPair, initialGain, faultCode =>
            {
                string mapped = faultCode == "underrun_timeout" ? null : faultCode;
                if (mapped != null)
                    SetFailure(mapped, "虚拟麦克风输出中断，已自动停止采集。", false);
                StopSession(true, false);
            });

            lock (sync)
            {
                if (disposed || sessionState != "waiting")
                {
                    return;
                }
                activeClient = client;
                activeSsl = ssl;
                activeSink = sink;
                sessionState = "active";
                statusMessage = "麦克风采集中";
                lastErrorCode = null;
                becameActive = true;
            }

            // Send Ready frame: version=1, format=1 (48kHz s16le mono), frameMs=10
            var readyPayload = new byte[] { WireVersion, FormatPcm48kMono16, FrameDurationMs };
            WriteFrame(ssl, FrameReady, 0, readyPayload, 0, ReadyPayloadBytes);

            client.ReceiveTimeout = 1000;
            uint expectedSeq = 1;
            var pcmBuffer = new byte[AudioPayloadBytes];

            while (!disposed)
            {
                byte type;
                int len;
                uint frameSeq;
                if (!ReadFrame(ssl, scratch, out type, out len, out frameSeq))
                    break;

                if (frameSeq != expectedSeq)
                {
                    RecordProtocolFault("protocol_unsupported");
                    break;
                }
                expectedSeq = unchecked(expectedSeq + 1);

                if (type == FrameAudio)
                {
                    if (len != AudioPayloadBytes)
                    {
                        RecordProtocolFault("protocol_unsupported");
                        break;
                    }
                    Buffer.BlockCopy(scratch, HeaderBytes, pcmBuffer, 0, AudioPayloadBytes);
                    sink.EnqueuePcm16Mono(pcmBuffer);
                    Array.Clear(pcmBuffer, 0, pcmBuffer.Length);

                    long dropped, under;
                    int qMs;
                    string sinkErr;
                    sink.ReadStats(out dropped, out under, out qMs, out sinkErr);
                    lock (sync)
                    {
                        framesReceived++;
                        framesDropped = dropped;
                        underruns = under;
                        queueMs = qMs;
                    }
                }
                else if (type == FrameStop)
                {
                    if (len != 0) RecordProtocolFault("protocol_unsupported");
                    break;
                }
                else if (type == FramePing)
                {
                    if (len != 0)
                    {
                        RecordProtocolFault("protocol_unsupported");
                        break;
                    }
                    WriteFrame(ssl, FramePong, frameSeq, null, 0, 0);
                }
                else if (type == FramePong)
                {
                    if (len != 0)
                    {
                        RecordProtocolFault("protocol_unsupported");
                        break;
                    }
                }
                else
                {
                    RecordProtocolFault("protocol_unsupported");
                    break;
                }
            }
        }
        catch (AuthenticationException)
        {
            RecordAuthRejection("auth_rejected");
        }
        catch (IOException)
        {
            // Disconnected or 1-second receive timeout -> cleanly stop and require re-authorization.
        }
        catch (SocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException error)
        {
            string mapped = IsKnownErrorCode(error.Message) ? error.Message : "device_invalidated";
            SetFailure(mapped, "无法打开虚拟麦克风输出，请检查设备格式与路由状态。", false);
        }
        finally
        {
            if (!handshakeDecremented) Interlocked.Decrement(ref activeHandshakes);
            if (sink != null)
            {
                try { sink.Stop(); }
                catch (Exception) { }
                try { sink.Dispose(); }
                catch (Exception) { }
            }
            if (ssl != null)
            {
                try { ssl.Dispose(); }
                catch (Exception) { }
            }
            SafeClose(client);
            if (becameActive)
            {
                lock (sync)
                {
                    if (ReferenceEquals(activeClient, client)) activeClient = null;
                    if (ReferenceEquals(activeSsl, ssl)) activeSsl = null;
                    if (ReferenceEquals(activeSink, sink)) activeSink = null;
                    activeSlot = 0;
                    activeDeviceId = null;
                    pendingAuth = null;
                    queueMs = 0;
                    if (sessionState == "active")
                    {
                        sessionState = "off";
                        statusMessage = "麦克风已关闭";
                    }
                }
            }
        }
    }

    internal void OnDeviceDenied(int slot, string deviceId)
    {
        lock (sync)
        {
            if (sessionState != "waiting" || activeSlot != slot) return;
            if (deviceId != null && activeDeviceId != null && !string.Equals(activeDeviceId, deviceId, StringComparison.OrdinalIgnoreCase)) return;
            InvalidatePendingLocked();
            activeSlot = 0;
            activeDeviceId = null;
            sessionState = "off";
            lastErrorCode = "permission_denied";
            statusMessage = "设备端已拒绝麦克风授权。";
        }
    }

    internal void OnDeviceDisconnected(int slot)
    {
        bool affected;
        lock (sync) affected = (sessionState == "waiting" || sessionState == "active") && activeSlot == slot;
        if (affected) StopSession(false, false);
    }

    internal void ValidateActiveRoute()
    {
        AudioDefaultEndpoints.VirtualMicPair pair;
        lock (sync)
        {
            if (sessionState != "active" && sessionState != "waiting") return;
            pair = activePair;
        }
        if (pair == null) return;
        var eval = EvaluateEndpoints(pair.PairId);
        bool stillValid = eval.Selected != null && eval.Selected.Usable &&
            string.Equals(eval.Selected.RenderEndpointId, pair.RenderEndpointId, StringComparison.OrdinalIgnoreCase);
        if (!stillValid)
        {
            string code = eval.DefaultRenderConflict || eval.FollowConflict ? "route_conflict" : "device_invalidated";
            SetFailure(code, code == "route_conflict"
                ? "系统默认播放设备或声音跟随路由发生变化，已自动停止麦克风。"
                : "虚拟麦克风设备已断开或失效，已自动停止麦克风。", false);
            StopSession(true, false);
        }
    }

    internal void StopSession(bool notifyRemote, bool markMuted)
    {
        TcpClient client;
        SslStream ssl;
        IOutputSink sink;
        int slotToStop;

        lock (sync)
        {
            InvalidatePendingLocked();
            slotToStop = activeSlot;
            client = activeClient;
            ssl = activeSsl;
            sink = activeSink;
            activeClient = null;
            activeSsl = null;
            activeSink = null;
            activeSlot = 0;
            activeDeviceId = null;
            queueMs = 0;
            sessionState = markMuted ? "muted" : "off";
            statusMessage = markMuted ? "麦克风已静音并停止采集" : "麦克风已关闭";
        }

        if (sink != null)
        {
            try { sink.ClearQueue(); }
            catch (Exception) { }
            try { sink.Stop(); }
            catch (Exception) { }
            try { sink.Dispose(); }
            catch (Exception) { }
        }
        if (ssl != null)
        {
            try { WriteFrame(ssl, FrameStop, 0, null, 0, 0); }
            catch (Exception) { }
            try { ssl.Dispose(); }
            catch (Exception) { }
        }
        SafeClose(client);
        if (notifyRemote && slotToStop != 0 && sendRemoteStop != null)
        {
            try { sendRemoteStop(slotToStop); }
            catch (Exception) { }
        }
    }

    internal object DescribeUiState()
    {
        var eval = EvaluateEndpoints();
        bool installed = addonManager == null || addonManager.Ready;
        lock (sync)
        {
            string effectiveState = !installed ? "not-installed"
                : (sessionState == "off" && eval.Pairs.Length == 0 ? "driver-missing" : sessionState);
            var endpointItems = eval.Pairs.Select(pair => new
            {
                id = pair.PairId,
                kind = pair.Kind,
                label = pair.DisplayLabel,
                usable = pair.Usable,
                defaultRenderConflict = pair.DefaultRenderConflict,
                followConflict = pair.FollowConflict
            }).ToArray();

            return new
            {
                installed = installed,
                sessionState = effectiveState,
                active = sessionState == "active",
                waiting = sessionState == "waiting",
                muted = sessionState == "muted",
                activeSlot = activeSlot,
                activeDeviceId = activeDeviceId,
                selectedEndpointId = eval.Selected == null ? preferences.PreferredEndpointPairId : eval.Selected.PairId,
                selectedEndpointKind = eval.Selected == null ? null : eval.Selected.Kind,
                preferredSlot = preferences.PreferredSlot,
                preferredSourceDeviceId = preferences.PreferredSourceDeviceId,
                gainDb = preferences.GainDb,
                endpoints = endpointItems,
                hasUsableEndpoint = eval.Pairs.Any(pair => pair.Usable),
                defaultRenderConflict = eval.DefaultRenderConflict || defaultRenderConflict,
                followConflict = eval.FollowConflict || followConflict,
                lastErrorCode = lastErrorCode,
                statusMessage = !installed ? "轻量化麦克风插件未安装"
                    : (effectiveState == "driver-missing" ? "未检测到独立虚拟麦克风设备" : statusMessage)
            };
        }
    }

    internal object DescribeDiagnostic()
    {
        var eval = EvaluateEndpoints();
        bool installed = addonManager != null && addonManager.Ready;
        string pkgState = addonManager == null ? "installed" : addonManager.PackageState;
        string addonVer = addonManager == null ? null : addonManager.InstalledVersion;

        lock (sync)
        {
            string diagState = !installed && addonManager != null ? "not-installed"
                : (sessionState == "off" && eval.Pairs.Length == 0 ? "driver-missing" : sessionState);
            string kind = activePair != null ? activePair.Kind : (eval.Selected != null ? eval.Selected.Kind : null);
            return new
            {
                schemaVersion = 1,
                packageState = pkgState,
                addonVersion = addonVer,
                wireVersion = (int)WireVersion,
                sessionState = diagState,
                activeSlot = activeSlot,
                endpointKind = kind,
                formatVerified = formatVerified,
                defaultRenderConflict = eval.DefaultRenderConflict || defaultRenderConflict,
                followConflict = eval.FollowConflict || followConflict,
                framesReceived = framesReceived,
                framesDropped = framesDropped,
                underruns = underruns,
                queueMs = queueMs,
                lastErrorCode = IsKnownErrorCode(lastErrorCode) ? lastErrorCode : null
            };
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        StopSession(true, false);
        lock (sync)
        {
            if (serverCertificate != null)
            {
                serverCertificate.Dispose();
                serverCertificate = null;
            }
        }
    }

    internal static bool ReadFrame(Stream stream, byte[] buffer, out byte type, out int payloadLength, out uint sequence)
    {
        type = 0;
        payloadLength = 0;
        sequence = 0;
        if (!ReadExact(stream, buffer, 0, HeaderBytes)) return false;

        type = buffer[0];
        payloadLength = (buffer[1] << 8) | buffer[2];
        sequence = ((uint)buffer[3] << 24) | ((uint)buffer[4] << 16) | ((uint)buffer[5] << 8) | buffer[6];

        if (!IsValidFrameLength(type, payloadLength)) return false;
        if (payloadLength > 0 && !ReadExact(stream, buffer, HeaderBytes, payloadLength)) return false;
        return true;
    }

    internal static bool IsValidFrameLength(byte type, int length)
    {
        switch (type)
        {
            case FrameAuth: return length == AuthPayloadBytes;
            case FrameReady: return length == ReadyPayloadBytes;
            case FrameAudio: return length == AudioPayloadBytes;
            case FrameStop: return length == 0;
            case FramePing: return length == 0;
            case FramePong: return length == 0;
            default: return false;
        }
    }

    internal static void WriteFrame(Stream stream, byte type, uint sequence, byte[] payload, int offset, int length)
    {
        var frame = new byte[HeaderBytes + length];
        frame[0] = type;
        frame[1] = (byte)((length >> 8) & 0xFF);
        frame[2] = (byte)(length & 0xFF);
        frame[3] = (byte)((sequence >> 24) & 0xFF);
        frame[4] = (byte)((sequence >> 16) & 0xFF);
        frame[5] = (byte)((sequence >> 8) & 0xFF);
        frame[6] = (byte)(sequence & 0xFF);
        if (length > 0 && payload != null)
            Buffer.BlockCopy(payload, offset, frame, HeaderBytes, length);
        stream.Write(frame, 0, frame.Length);
        stream.Flush();
    }

    private static bool ReadExact(Stream stream, byte[] buffer, int offset, int count)
    {
        int readTotal = 0;
        while (readTotal < count)
        {
            int n = stream.Read(buffer, offset + readTotal, count - readTotal);
            if (n <= 0) return false;
            readTotal += n;
        }
        return true;
    }

    private static bool ConstantTimeEquals(byte[] expected, byte[] actual, int actualOffset, int length)
    {
        if (expected == null || actual == null || expected.Length != length || actualOffset + length > actual.Length)
            return false;
        int diff = 0;
        for (int i = 0; i < length; i++)
            diff |= expected[i] ^ actual[actualOffset + i];
        return diff == 0;
    }

    private static bool IsKnownErrorCode(string code)
    {
        switch (code)
        {
            case "driver_missing":
            case "route_conflict":
            case "format_mismatch":
            case "permission_denied":
            case "auth_rejected":
            case "device_invalidated":
            case "protocol_unsupported":
                return true;
            default:
                return false;
        }
    }

    private void InvalidatePendingLocked()
    {
        if (pendingAuth != null)
        {
            if (pendingAuth.Token != null) Array.Clear(pendingAuth.Token, 0, pendingAuth.Token.Length);
            pendingAuth.Consumed = true;
            pendingAuth = null;
        }
    }

    private void RecordAuthRejection(string code)
    {
        lock (sync)
        {
            if (IsKnownErrorCode(code)) lastErrorCode = code;
        }
    }

    private void RecordProtocolFault(string code)
    {
        lock (sync)
        {
            lastErrorCode = code;
            statusMessage = "音频连接协议校验失败，已断开。";
        }
    }

    private void SetFailure(string code, string message, bool keepOff)
    {
        lock (sync)
        {
            lastErrorCode = IsKnownErrorCode(code) ? code : "device_invalidated";
            statusMessage = message;
            if (!keepOff && sessionState != "active") sessionState = "error";
        }
    }

    private static PrepareResult Reject(string code, string message)
    {
        return new PrepareResult { Accepted = false, ErrorCode = code, Message = message };
    }

    private void EnsureCertificate()
    {
        lock (sync)
        {
            if (serverCertificate != null && serverFingerprint128 != null) return;
            serverCertificate = certificateFactory != null ? certificateFactory() : LoadOrCreateServerCertificate();
            using (var sha = SHA256.Create())
            {
                byte[] full = sha.ComputeHash(serverCertificate.RawData);
                serverFingerprint128 = new byte[16];
                Buffer.BlockCopy(full, 0, serverFingerprint128, 0, 16);
            }
        }
    }

    internal static X509Certificate2 CreateEphemeralSelfSignedCertificate()
    {
        using (var rsa = new RSACng(2048))
        {
            var request = new CertificateRequest("CN=TabletDisplay-MicReturn", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using (var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(2)))
            {
                string secret = Guid.NewGuid().ToString("N");
                byte[] pfx = created.Export(X509ContentType.Pfx, secret);
                try
                {
                    return new X509Certificate2(pfx, secret, X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
                }
                finally
                {
                    Array.Clear(pfx, 0, pfx.Length);
                }
            }
        }
    }

    private X509Certificate2 LoadOrCreateServerCertificate()
    {
        const string pfxPassword = "TabletDisplayMicIdentity";
        try
        {
            if (File.Exists(IdentityPath))
            {
                byte[] protectedBytes = File.ReadAllBytes(IdentityPath);
                byte[] pfx = ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);
                try
                {
                    var cert = new X509Certificate2(pfx, pfxPassword, X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
                    if (cert.NotAfter > DateTime.UtcNow.AddDays(7)) return cert;
                    cert.Dispose();
                }
                finally
                {
                    Array.Clear(pfx, 0, pfx.Length);
                }
            }
        }
        catch (Exception) { }

        using (var rsa = new RSACng(2048))
        {
            var request = new CertificateRequest("CN=TabletDisplay-MicReturn", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using (var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(2)))
            {
                byte[] pfx = created.Export(X509ContentType.Pfx, pfxPassword);
                try
                {
                    try
                    {
                        Directory.CreateDirectory(dataDirectory);
                        byte[] protectedBytes = ProtectedData.Protect(pfx, null, DataProtectionScope.CurrentUser);
                        File.WriteAllBytes(IdentityPath, protectedBytes);
                    }
                    catch (Exception) { }
                    return new X509Certificate2(pfx, pfxPassword, X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
                }
                finally
                {
                    Array.Clear(pfx, 0, pfx.Length);
                }
            }
        }
    }

    private OutputProbe DefaultProbeOutput(AudioDefaultEndpoints.VirtualMicPair pair)
    {
        var assembly = addonManager == null ? null : addonManager.EnsureAddonAssemblyLoaded();
        if (assembly == null) return new OutputProbe { FormatVerified = false, ErrorCode = "driver_missing" };
        Type outputType = assembly.GetType("TabletDisplay.MicAddon.WasapiMicOutput", false);
        if (outputType == null) return new OutputProbe { FormatVerified = false, ErrorCode = "protocol_unsupported" };
        MethodInfo probeMethod = outputType.GetMethod("ProbeEndpoint", BindingFlags.Public | BindingFlags.Static);
        if (probeMethod == null) return new OutputProbe { FormatVerified = false, ErrorCode = "protocol_unsupported" };
        object raw = probeMethod.Invoke(null, new object[] { pair.RenderEndpointId, pair.CaptureEndpointId, pair.Kind });
        if (raw == null) return new OutputProbe { FormatVerified = false, ErrorCode = "device_invalidated" };
        Type resultType = raw.GetType();
        bool ok = (bool)resultType.GetProperty("FormatVerified").GetValue(raw, null);
        string err = (string)resultType.GetProperty("ErrorCode").GetValue(raw, null);
        return new OutputProbe { FormatVerified = ok, ErrorCode = err };
    }

    private IOutputSink DefaultOpenOutput(AudioDefaultEndpoints.VirtualMicPair pair, double gainDb, Action<string> onFault)
    {
        var assembly = addonManager == null ? null : addonManager.EnsureAddonAssemblyLoaded();
        if (assembly == null) throw new InvalidOperationException("driver_missing");
        Type outputType = assembly.GetType("TabletDisplay.MicAddon.WasapiMicOutput", false);
        if (outputType == null) throw new InvalidOperationException("protocol_unsupported");
        MethodInfo openMethod = outputType.GetMethod("Open", BindingFlags.Public | BindingFlags.Static);
        if (openMethod == null) throw new InvalidOperationException("protocol_unsupported");
        object instance;
        try
        {
            instance = openMethod.Invoke(null, new object[] { pair.RenderEndpointId, pair.CaptureEndpointId, pair.Kind, gainDb, onFault });
        }
        catch (TargetInvocationException tie)
        {
            if (tie.InnerException != null) throw tie.InnerException;
            throw;
        }
        return new ReflectedOutputSink(instance);
    }

    private sealed class ReflectedOutputSink : IOutputSink
    {
        private readonly object instance;
        private readonly MethodInfo enqueueMethod;
        private readonly MethodInfo setGainMethod;
        private readonly MethodInfo clearMethod;
        private readonly MethodInfo stopMethod;
        private readonly MethodInfo snapshotMethod;
        private readonly MethodInfo disposeMethod;

        internal ReflectedOutputSink(object instance)
        {
            this.instance = instance;
            Type type = instance.GetType();
            enqueueMethod = type.GetMethod("EnqueuePcm16Mono");
            setGainMethod = type.GetMethod("SetGainDb");
            clearMethod = type.GetMethod("ClearQueue");
            stopMethod = type.GetMethod("Stop");
            snapshotMethod = type.GetMethod("Snapshot");
            disposeMethod = type.GetMethod("Dispose");
        }

        public void EnqueuePcm16Mono(byte[] frameBytes)
        {
            enqueueMethod.Invoke(instance, new object[] { frameBytes });
        }

        public void SetGainDb(double gainDb)
        {
            setGainMethod.Invoke(instance, new object[] { gainDb });
        }

        public void ClearQueue()
        {
            clearMethod.Invoke(instance, null);
        }

        public void Stop()
        {
            stopMethod.Invoke(instance, null);
        }

        public void ReadStats(out long framesDropped, out long underruns, out int queueMs, out string lastErrorCode)
        {
            object snap = snapshotMethod.Invoke(instance, null);
            Type t = snap.GetType();
            framesDropped = (long)t.GetProperty("FramesDropped").GetValue(snap, null);
            underruns = (long)t.GetProperty("Underruns").GetValue(snap, null);
            queueMs = (int)t.GetProperty("QueueMs").GetValue(snap, null);
            lastErrorCode = (string)t.GetProperty("LastErrorCode").GetValue(snap, null);
        }

        public void Dispose()
        {
            disposeMethod.Invoke(instance, null);
        }
    }

    private static void SafeClose(TcpClient client)
    {
        if (client == null) return;
        try { client.Close(); }
        catch (Exception) { }
    }
}
