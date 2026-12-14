using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Serialization;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

internal static class MicAddonChecks
{
    private static int passed;

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException("FAIL " + label);
        passed++;
        Console.WriteLine("PASS " + label);
    }

    private sealed class MemoryOutputSink : MicReturnSession.IOutputSink
    {
        private readonly object sync = new object();
        private readonly List<byte[]> receivedFrames = new List<byte[]>();
        private readonly Queue<byte[]> queue = new Queue<byte[]>();
        private double gainDb;
        private long dropped;
        private bool stopped;
        public bool Cleared { get; private set; }
        public bool Disposed { get; private set; }

        public int ReceivedCount { get { lock (sync) return receivedFrames.Count; } }
        public int QueueCount { get { lock (sync) return queue.Count; } }
        public double GainDb { get { lock (sync) return gainDb; } }

        public void EnqueuePcm16Mono(byte[] frameBytes)
        {
            lock (sync)
            {
                if (stopped) return;
                var copy = new byte[frameBytes.Length];
                Buffer.BlockCopy(frameBytes, 0, copy, 0, frameBytes.Length);
                receivedFrames.Add(copy);
                while (queue.Count >= 6)
                {
                    queue.Dequeue();
                    dropped++;
                }
                queue.Enqueue(copy);
            }
        }

        public void SetGainDb(double value)
        {
            lock (sync) gainDb = value;
        }

        public void ClearQueue()
        {
            lock (sync)
            {
                queue.Clear();
                Cleared = true;
            }
        }

        public void Stop()
        {
            lock (sync)
            {
                stopped = true;
                queue.Clear();
                Cleared = true;
            }
        }

        public void ReadStats(out long framesDropped, out long underrunCount, out int queueMs, out string lastErrorCode)
        {
            lock (sync)
            {
                framesDropped = dropped;
                underrunCount = 0;
                queueMs = queue.Count * 10;
                lastErrorCode = null;
            }
        }

        public void Dispose()
        {
            Stop();
            Disposed = true;
        }
    }

    private static byte[] Sha256First16(byte[] data)
    {
        using (var sha = SHA256.Create())
        {
            byte[] full = sha.ComputeHash(data);
            var fp = new byte[16];
            Buffer.BlockCopy(full, 0, fp, 0, 16);
            return fp;
        }
    }

    private static bool BytesEqual(byte[] a, byte[] b)
    {
        if (a == null || b == null || a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
        return true;
    }

    private static int Main(string[] args)
    {
        if (args.Length < 3)
        {
            Console.Error.WriteLine("Usage: MicAddonChecks <tempLab> <addonDllPath> <apiPort>");
            return 2;
        }
        string lab = args[0];
        string addonDllPath = args[1];
        int apiPort = int.Parse(args[2]);

        try
        {
            TestEndpointRoutingIsolation();
            TestAddonDllDspAndFormatValidation(addonDllPath);
            TestTlsWireProtocolAndConcurrency(lab);
            TestControlPanelRoutesAndDiagnostics(lab, addonDllPath, apiPort);
            Console.WriteLine("MIC_ADDON_CHECKS_TOTAL " + passed + " PASS");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.ToString());
            return 1;
        }
    }

    private static void TestEndpointRoutingIsolation()
    {
        const string cableInput = "{0.0.0.00000000}.{11111111-1111-1111-1111-111111111111}";
        const string cableIn16 = "{0.0.0.00000000}.{11111111-1111-1111-1111-111111111112}";
        const string cableOutput = "{0.0.1.00000000}.{11111111-1111-1111-1111-111111111113}";
        const string steamSpkRender = "{0.0.0.00000000}.{22222222-2222-2222-2222-222222222221}";
        const string steamSpkCap = "{0.0.1.00000000}.{22222222-2222-2222-2222-222222222222}";
        const string steamMicRender = "{0.0.0.00000000}.{33333333-3333-3333-3333-333333333331}";
        const string steamMicCap = "{0.0.1.00000000}.{33333333-3333-3333-3333-333333333332}";
        const string cableARender = "{0.0.0.00000000}.{44444444-4444-4444-4444-444444444441}";
        const string cableACap = "{0.0.1.00000000}.{44444444-4444-4444-4444-444444444442}";

        var onlyStandardAndSpeakers = new[]
        {
            new AudioDefaultEndpoints.Endpoint(cableInput, 0, "VB-Audio Virtual Cable", "CABLE Input", "inst-1", "{c-vb}", "CABLE Input"),
            new AudioDefaultEndpoints.Endpoint(cableIn16, 0, "VB-Audio Virtual Cable", "CABLE In 16 Ch", "inst-2", "{c-vb}", "CABLE In 16 Ch"),
            new AudioDefaultEndpoints.Endpoint(cableOutput, 1, "VB-Audio Virtual Cable", "CABLE Output", "inst-3", "{c-vb}", "CABLE Output"),
            new AudioDefaultEndpoints.Endpoint(steamSpkRender, 0, "Steam Streaming Speakers", "Speakers", "inst-4", "{c-spk}", "Steam Streaming Speakers"),
            new AudioDefaultEndpoints.Endpoint(steamSpkCap, 1, "Steam Streaming Speakers", "Capture", "inst-5", "{c-spk}", "Steam Streaming Speakers")
        };
        var defaults = new[] { "{0.0.0.00000000}.{99999999-9999-9999-9999-999999999999}", null, null, null, null, null };

        var eval1 = AudioDefaultEndpoints.EvaluateVirtualMicPairs(onlyStandardAndSpeakers, defaults, new[] { cableInput }, null);
        Check(eval1.Pairs.Length == 0 && eval1.Selected == null && eval1.ErrorCode == "driver_missing",
            "reject standard VB-CABLE (including In 16 Ch) and Steam Streaming Speakers");

        var withIndependent = onlyStandardAndSpeakers.Concat(new[]
        {
            new AudioDefaultEndpoints.Endpoint(steamMicRender, 0, "Steam Streaming Microphone", "Render", "inst-6", "{c-smic}", "Steam Streaming Microphone"),
            new AudioDefaultEndpoints.Endpoint(steamMicCap, 1, "Steam Streaming Microphone", "Capture", "inst-7", "{c-smic}", "Steam Streaming Microphone"),
            new AudioDefaultEndpoints.Endpoint(cableARender, 0, "VB-Audio Cable A", "CABLE-A Input", "inst-8", "{c-vba}", "CABLE-A Input"),
            new AudioDefaultEndpoints.Endpoint(cableACap, 1, "VB-Audio Cable A", "CABLE-A Output", "inst-9", "{c-vba}", "CABLE-A Output")
        }).ToArray();

        var eval2 = AudioDefaultEndpoints.EvaluateVirtualMicPairs(withIndependent, defaults, new[] { cableInput }, null);
        Check(eval2.Pairs.Length == 2 && eval2.Selected != null && eval2.Selected.Usable &&
            eval2.Selected.Kind == "steam-streaming-microphone" && eval2.ErrorCode == null,
            "accept independent Steam Streaming Microphone and VB-Audio Cable A alongside Sound Follow VB-CABLE");

        // Default render role conflict on Steam Mic -> falls back or rejects when explicitly preferred
        var defaultOnSteam = new[] { steamMicRender, null, null, null, null, null };
        var eval3 = AudioDefaultEndpoints.EvaluateVirtualMicPairs(withIndependent, defaultOnSteam, new[] { cableInput }, null, eval2.Selected.PairId);
        Check(eval3.ErrorCode == "route_conflict" && eval3.DefaultRenderConflict && !eval3.Selected.Usable,
            "reject virtual mic pair when render side is system default playback device");

        // Sound Follow conflict on Cable A
        var cableAPair = eval2.Pairs.First(p => p.Kind == "vb-cable-a");
        var eval4 = AudioDefaultEndpoints.EvaluateVirtualMicPairs(withIndependent, defaults, new[] { cableARender }, null, cableAPair.PairId);
        Check(eval4.ErrorCode == "route_conflict" && eval4.FollowConflict && !eval4.Selected.Usable,
            "reject virtual mic pair when render side is reserved by Audio Follow");

        // Ambiguous duplicate render mapping rejected
        var ambiguous = new[]
        {
            new AudioDefaultEndpoints.Endpoint(steamMicRender, 0, "Steam Streaming Microphone", "Render 1", "i1", "{c-dup}", "SM1"),
            new AudioDefaultEndpoints.Endpoint("{0.0.0.00000000}.{33333333-3333-3333-3333-333333333339}", 0, "Steam Streaming Microphone", "Render 2", "i2", "{c-dup}", "SM2"),
            new AudioDefaultEndpoints.Endpoint(steamMicCap, 1, "Steam Streaming Microphone", "Capture", "i3", "{c-dup}", "SM Cap")
        };
        var eval5 = AudioDefaultEndpoints.EvaluateVirtualMicPairs(ambiguous, defaults, null, null);
        Check(eval5.Pairs.Length == 0 && eval5.ErrorCode == "driver_missing",
            "reject ambiguous multi-render virtual mic mapping");

        // AudioFollowDisplay conflict helper
        var follow = new AudioFollowDisplay(
            Path.Combine(Path.GetTempPath(), "mic-follow-test-" + Guid.NewGuid().ToString("N") + ".json"),
            () => new Dictionary<string, List<AudioFollowDisplay.AppProcess>>(),
            () => null,
            () => cableInput,
            () => cableInput);
        Check(follow.ConflictsWithMicEndpoint(cableInput, AudioDefaultEndpoints.DeviceIdentityKey(onlyStandardAndSpeakers[0]), onlyStandardAndSpeakers),
            "AudioFollowDisplay detects conflict with standard VB-CABLE");
        Check(!follow.ConflictsWithMicEndpoint(steamMicRender, AudioDefaultEndpoints.DeviceIdentityKey(withIndependent[5]), withIndependent),
            "AudioFollowDisplay allows independent Steam Streaming Microphone");
    }

    private static void TestAddonDllDspAndFormatValidation(string addonDllPath)
    {
        Check(File.Exists(addonDllPath), "built TabletDisplay.MicAddon.dll exists");
        var asm = Assembly.Load(File.ReadAllBytes(addonDllPath));
        Type outputType = asm.GetType("TabletDisplay.MicAddon.WasapiMicOutput", true);
        Type engineType = asm.GetType("TabletDisplay.MicAddon.MicAudioEngine", true);

        // ValidateFormats checks
        MethodInfo validate = outputType.GetMethod("ValidateFormats", BindingFlags.Public | BindingFlags.Static);
        object steamOk = validate.Invoke(null, new object[] { "steam-streaming-microphone", 48000, 2, 32, true, 48000, 2, 32, true, false });
        Check((bool)steamOk.GetType().GetProperty("FormatVerified").GetValue(steamOk, null),
            "ValidateFormats accepts matching Steam 48kHz stereo 32-bit render+capture");

        object steam8ch = validate.Invoke(null, new object[] { "steam-streaming-microphone", 48000, 8, 32, true, 48000, 2, 32, true, false });
        Check(!(bool)steam8ch.GetType().GetProperty("FormatVerified").GetValue(steam8ch, null) &&
            (string)steam8ch.GetType().GetProperty("ErrorCode").GetValue(steam8ch, null) == "format_mismatch",
            "ValidateFormats rejects Steam 8-channel format mismatch");

        object steamMismatchBits = validate.Invoke(null, new object[] { "steam-streaming-microphone", 48000, 2, 32, true, 48000, 2, 16, false, false });
        Check(!(bool)steamMismatchBits.GetType().GetProperty("FormatVerified").GetValue(steamMismatchBits, null) &&
            (string)steamMismatchBits.GetType().GetProperty("ErrorCode").GetValue(steamMismatchBits, null) == "format_mismatch",
            "ValidateFormats rejects Steam render/capture bit-depth mismatch");

        object otherActive = validate.Invoke(null, new object[] { "vb-cable-a", 48000, 2, 32, true, 48000, 2, 32, true, true });
        Check(!(bool)otherActive.GetType().GetProperty("FormatVerified").GetValue(otherActive, null) &&
            (string)otherActive.GetType().GetProperty("ErrorCode").GetValue(otherActive, null) == "route_conflict",
            "ValidateFormats rejects endpoint with another active audio session");

        // DSP engine tests: gain clamping/saturation, queue cap 6 frames, underrun silence + timeout, stop clear
        object engine = Activator.CreateInstance(engineType);
        MethodInfo setGain = engineType.GetMethod("SetGainDb");
        MethodInfo enqueue = engineType.GetMethod("EnqueuePcm16Mono");
        MethodInfo dequeue = engineType.GetMethod("DequeueProcessedMonoFrame");
        MethodInfo clear = engineType.GetMethod("Clear");
        MethodInfo snapshot = engineType.GetMethod("Snapshot");
        MethodInfo encodeTarget = engineType.GetMethod("EncodeTargetFrame", BindingFlags.Public | BindingFlags.Static);

        // Gain +12 dB saturates 20000 -> 32767
        setGain.Invoke(engine, new object[] { 18.0 }); // clamped to +12 dB
        double actualGain = (double)engineType.GetProperty("GainDb").GetValue(engine, null);
        Check(Math.Abs(actualGain - 12.0) < 0.001, "gain clamped to +12 dB maximum");

        // Enqueue 8 frames -> max 6 retained, 2 dropped
        for (int f = 0; f < 8; f++)
        {
            var pcm = new byte[960];
            short val = (short)(f == 2 ? 20000 : (1000 + f));
            for (int i = 0; i < 480; i++)
            {
                pcm[i * 2] = (byte)(val & 0xFF);
                pcm[i * 2 + 1] = (byte)((val >> 8) & 0xFF);
            }
            enqueue.Invoke(engine, new object[] { pcm });
        }
        object snap1 = snapshot.Invoke(engine, new object[] { null });
        Check((long)snap1.GetType().GetProperty("FramesDropped").GetValue(snap1, null) == 2 &&
            (int)snap1.GetType().GetProperty("QueueMs").GetValue(snap1, null) == 60,
            "MicAudioEngine caps queue at 6 frames (60 ms) and drops 2 oldest frames");

        object[] deqArgs = new object[] { false };
        short[] frameOut = (short[])dequeue.Invoke(engine, deqArgs);
        Check(frameOut.Length == 480 && frameOut[0] == short.MaxValue && !(bool)deqArgs[0],
            "MicAudioEngine applies +12 dB gain with hard saturation clipping");

        // Mono-to-stereo Float32 encoding
        byte[] stereoFloat = (byte[])encodeTarget.Invoke(null, new object[] { frameOut, 2, 32, true });
        Check(stereoFloat.Length == 480 * 2 * 4 &&
            Math.Abs(BitConverter.ToSingle(stereoFloat, 0) - BitConverter.ToSingle(stereoFloat, 4)) < 1e-6f,
            "EncodeTargetFrame expands mono to dual-channel Float32");

        // Clear/Mute leaves 0 frames and outputs exact zero silence + triggers 1000 ms underrun timeout
        clear.Invoke(engine, null);
        object snapCleared = snapshot.Invoke(engine, new object[] { null });
        Check((int)snapCleared.GetType().GetProperty("QueueMs").GetValue(snapCleared, null) == 0,
            "Clear empties buffer with zero residual frames");

        bool timedOut = false;
        bool allZero = true;
        for (int i = 0; i < 100; i++)
        {
            object[] uArgs = new object[] { false };
            short[] silence = (short[])dequeue.Invoke(engine, uArgs);
            if (silence.Any(s => s != 0)) allZero = false;
            if ((bool)uArgs[0]) timedOut = true;
        }
        Check(allZero && timedOut, "underrun outputs pure zeros and signals timeout at 1000 ms");
    }

    private static void TestTlsWireProtocolAndConcurrency(string lab)
    {
        const string steamMicRender = "{0.0.0.00000000}.{55555555-5555-5555-5555-555555555551}";
        const string steamMicCap = "{0.0.1.00000000}.{55555555-5555-5555-5555-555555555552}";
        var activeEndpoints = new[]
        {
            new AudioDefaultEndpoints.Endpoint(steamMicRender, 0, "Steam Streaming Microphone", "Render", "i1", "{c-test}", "Steam Mic"),
            new AudioDefaultEndpoints.Endpoint(steamMicCap, 1, "Steam Streaming Microphone", "Capture", "i2", "{c-test}", "Steam Mic")
        };
        var defaults = new[] { "{0.0.0.00000000}.{99999999-9999-9999-9999-999999999999}", null, null, null, null, null };
        var followReserved = new string[0];

        MemoryOutputSink latestSink = null;
        int remoteStops = 0;
        string sessionDataDir = Path.Combine(lab, "mic-session-data");
        using (var cert = MicReturnSession.CreateEphemeralSelfSignedCertificate())
        using (var session = new MicReturnSession(
            null,
            sessionDataDir,
            () => activeEndpoints,
            () => defaults,
            () => followReserved,
            pair => new MicReturnSession.OutputProbe { FormatVerified = true },
            (pair, gain, onFault) => { latestSink = new MemoryOutputSink(); latestSink.SetGainDb(gain); return latestSink; },
            slot => Interlocked.Increment(ref remoteStops),
            () => new X509Certificate2(cert.Export(X509ContentType.Pfx, "test"), "test", X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet)))
        {
            var server = new TcpListener(IPAddress.Loopback, 0);
            server.Start();
            int port = ((IPEndPoint)server.LocalEndpoint).Port;
            var stopServer = false;
            var acceptThread = new Thread(() =>
            {
                while (!stopServer)
                {
                    try
                    {
                        var incoming = server.AcceptTcpClient();
                        ThreadPool.QueueUserWorkItem(_ =>
                        {
                            try
                            {
                                var hdr = new byte[4];
                                int got = 0;
                                while (got < 4)
                                {
                                    int n = incoming.GetStream().Read(hdr, got, 4 - got);
                                    if (n <= 0) { incoming.Close(); return; }
                                    got += n;
                                }
                                int magic = IPAddress.NetworkToHostOrder(BitConverter.ToInt32(hdr, 0));
                                if (magic == MicReturnSession.Magic)
                                    session.HandleIncomingClient(incoming);
                                else
                                {
                                    // Simulate legacy TDC8 path unaffected by TDM1
                                    incoming.GetStream().WriteByte(0x7e);
                                    incoming.Close();
                                }
                            }
                            catch (Exception)
                            {
                                try { incoming.Close(); } catch (Exception) { }
                            }
                        });
                    }
                    catch (SocketException) { break; }
                    catch (ObjectDisposedException) { break; }
                }
            }) { IsBackground = true };
            acceptThread.Start();

            try
            {
                // 1. Legacy TDC8 client succeeds on same port
                using (var legacy = new TcpClient("127.0.0.1", port))
                {
                    legacy.GetStream().Write(new byte[] { (byte)'T', (byte)'D', (byte)'C', (byte)'8' }, 0, 4);
                    Check(legacy.GetStream().ReadByte() == 0x7e, "legacy TDC8 companion path unaffected on shared port");
                }

                // 2. TDM1 rejected immediately when session is off
                using (var rejected = new TcpClient("127.0.0.1", port))
                {
                    rejected.ReceiveTimeout = 1000;
                    rejected.GetStream().Write(new byte[] { (byte)'T', (byte)'D', (byte)'M', (byte)'1' }, 0, 4);
                    int b = -1;
                    try { b = rejected.GetStream().ReadByte(); }
                    catch (IOException) { b = -1; }
                    Check(b == -1, "TDM1 connection rejected immediately when mic session is off");
                }

                // 3. Prepare session -> verify cert fingerprint & single-use token -> TLS 1.2 + fragmented Audio + Ping/Pong + Stop
                byte[] deliveredFp = null;
                byte[] deliveredToken = null;
                var prep = session.PrepareSession(1, "11111111-1111-1111-1111-111111111111", null, (fp, tok) =>
                {
                    deliveredFp = fp;
                    deliveredToken = tok;
                    return true;
                });
                Check(prep.Accepted && deliveredFp != null && deliveredFp.Length == 16 && deliveredToken != null && deliveredToken.Length == 16,
                    "PrepareSession issues 128-bit cert fingerprint and single-use 128-bit token");

                // 3a. Wrong fingerprint rejected on client side
                bool wrongPinRejected = false;
                using (var badPinClient = new TcpClient("127.0.0.1", port))
                {
                    badPinClient.GetStream().Write(new byte[] { (byte)'T', (byte)'D', (byte)'M', (byte)'1' }, 0, 4);
                    var wrongFp = new byte[16];
                    Buffer.BlockCopy(deliveredFp, 0, wrongFp, 0, 16);
                    wrongFp[0] ^= 0xFF;
                    using (var ssl = new SslStream(badPinClient.GetStream(), false,
                        (s, peerCert, chain, errs) => peerCert != null && BytesEqual(wrongFp, Sha256First16(peerCert.GetRawCertData()))))
                    {
                        try { ssl.AuthenticateAsClient("localhost", null, SslProtocols.Tls12, false); }
                        catch (AuthenticationException) { wrongPinRejected = true; }
                    }
                }
                Check(wrongPinRejected, "TLS client rejects mismatched 128-bit certificate fingerprint");

                // 3b. Two concurrent clients race with same single-use token -> strictly ONE succeeds!
                int raceSuccess = 0;
                int raceFail = 0;
                var barrier = new ManualResetEventSlim(false);
                var threads = new Thread[2];
                for (int idx = 0; idx < 2; idx++)
                {
                    threads[idx] = new Thread(() =>
                    {
                        barrier.Wait();
                        try
                        {
                            using (var c = new TcpClient("127.0.0.1", port))
                            {
                                c.ReceiveTimeout = 2500;
                                c.GetStream().Write(new byte[] { (byte)'T', (byte)'D', (byte)'M', (byte)'1' }, 0, 4);
                                using (var ssl = new SslStream(c.GetStream(), false,
                                    (s, peerCert, chain, errs) => peerCert != null && BytesEqual(deliveredFp, Sha256First16(peerCert.GetRawCertData()))))
                                {
                                    ssl.AuthenticateAsClient("localhost", null, SslProtocols.Tls12, false);
                                    MicReturnSession.WriteFrame(ssl, MicReturnSession.FrameAuth, 0, deliveredToken, 0, 16);
                                    var buf = new byte[MicReturnSession.HeaderBytes + MicReturnSession.AudioPayloadBytes];
                                    byte rType;
                                    int rLen;
                                    uint rSeq;
                                    if (MicReturnSession.ReadFrame(ssl, buf, out rType, out rLen, out rSeq) &&
                                        rType == MicReturnSession.FrameReady && rLen == 3 &&
                                        buf[MicReturnSession.HeaderBytes] == 1 &&
                                        buf[MicReturnSession.HeaderBytes + 1] == 1 &&
                                        buf[MicReturnSession.HeaderBytes + 2] == 10)
                                    {
                                        Interlocked.Increment(ref raceSuccess);
                                        // Send fragmented Audio frame (seq 1)
                                        var pcm = new byte[960];
                                        for (int i = 0; i < 480; i++)
                                        {
                                            short sample = (short)(Math.Sin(2.0 * Math.PI * 1000.0 * i / 48000.0) * 16000);
                                            pcm[i * 2] = (byte)(sample & 0xFF);
                                            pcm[i * 2 + 1] = (byte)((sample >> 8) & 0xFF);
                                        }
                                        var wireAudio = new byte[MicReturnSession.HeaderBytes + 960];
                                        wireAudio[0] = MicReturnSession.FrameAudio;
                                        wireAudio[1] = (byte)(960 >> 8);
                                        wireAudio[2] = (byte)(960 & 0xFF);
                                        wireAudio[6] = 1;
                                        Buffer.BlockCopy(pcm, 0, wireAudio, MicReturnSession.HeaderBytes, 960);
                                        // Split across 3 writes to test fragmentation
                                        ssl.Write(wireAudio, 0, 3);
                                        ssl.Flush();
                                        ssl.Write(wireAudio, 3, 200);
                                        ssl.Flush();
                                        ssl.Write(wireAudio, 203, wireAudio.Length - 203);
                                        ssl.Flush();

                                        // Send Ping (seq 2) -> expect Pong (seq 2)
                                        MicReturnSession.WriteFrame(ssl, MicReturnSession.FramePing, 2, null, 0, 0);
                                        byte pType;
                                        int pLen;
                                        uint pSeq;
                                        if (!MicReturnSession.ReadFrame(ssl, buf, out pType, out pLen, out pSeq) ||
                                            pType != MicReturnSession.FramePong || pSeq != 2)
                                            throw new IOException("Expected Pong seq 2");

                                        // Send Stop (seq 3)
                                        MicReturnSession.WriteFrame(ssl, MicReturnSession.FrameStop, 3, null, 0, 0);
                                    }
                                    else
                                    {
                                        Interlocked.Increment(ref raceFail);
                                    }
                                }
                            }
                        }
                        catch (Exception)
                        {
                            Interlocked.Increment(ref raceFail);
                        }
                    });
                    threads[idx].Start();
                }
                barrier.Set();
                foreach (var t in threads) t.Join(5000);

                Check(raceSuccess == 1 && raceFail == 1, "concurrent dual clients with same token: strictly 1 succeeds, 1 rejected");
                Check(latestSink != null && latestSink.ReceivedCount == 1 && latestSink.Cleared && latestSink.Disposed,
                    "fragmented Audio frame received and sink cleared/disposed on Stop");

                // 4. Reusing consumed token fails
                var reusedRejected = false;
                using (var reuse = new TcpClient("127.0.0.1", port))
                {
                    reuse.ReceiveTimeout = 1000;
                    reuse.GetStream().Write(new byte[] { (byte)'T', (byte)'D', (byte)'M', (byte)'1' }, 0, 4);
                    int b = -1;
                    try { b = reuse.GetStream().ReadByte(); }
                    catch (IOException) { b = -1; }
                    reusedRejected = b == -1;
                }
                Check(reusedRejected, "reused/consumed token rejected after session ends");

                // 5. No frames after Ready -> 1s idle timeout stops session cleanly
                var prep2 = session.PrepareSession(1, "11111111-1111-1111-1111-111111111111", null, (fp, tok) =>
                {
                    deliveredFp = fp;
                    deliveredToken = tok;
                    return true;
                });
                Check(prep2.Accepted, "second session prepared for idle-timeout test");
                using (var silent = new TcpClient("127.0.0.1", port))
                {
                    silent.ReceiveTimeout = 2500;
                    silent.GetStream().Write(new byte[] { (byte)'T', (byte)'D', (byte)'M', (byte)'1' }, 0, 4);
                    using (var ssl = new SslStream(silent.GetStream(), false,
                        (s, peerCert, chain, errs) => peerCert != null && BytesEqual(deliveredFp, Sha256First16(peerCert.GetRawCertData()))))
                    {
                        ssl.AuthenticateAsClient("localhost", null, SslProtocols.Tls12, false);
                        MicReturnSession.WriteFrame(ssl, MicReturnSession.FrameAuth, 0, deliveredToken, 0, 16);
                        var buf = new byte[MicReturnSession.HeaderBytes + MicReturnSession.AudioPayloadBytes];
                        byte rType; int rLen; uint rSeq;
                        Check(MicReturnSession.ReadFrame(ssl, buf, out rType, out rLen, out rSeq) && rType == MicReturnSession.FrameReady,
                            "silent client receives Ready before timeout");
                        // Wait for server 1s inactivity timeout to close connection
                        int closed = -1;
                        try { closed = ssl.ReadByte(); }
                        catch (IOException) { closed = -1; }
                        Check(closed == -1, "server closes silent mic stream after 1s inactivity timeout");
                    }
                }
                Thread.Sleep(150);
                Check(session.SessionState == "off", "session returns to off after inactivity timeout");

                // 6. Device denial on waiting session records permission_denied
                var prep3 = session.PrepareSession(1, "11111111-1111-1111-1111-111111111111", null, (fp, tok) => true);
                Check(prep3.Accepted && session.SessionState == "waiting", "third session waiting for Android consent");
                session.OnDeviceDenied(1, "11111111-1111-1111-1111-111111111111");
                Check(session.SessionState == "off" && session.LastErrorCode == "permission_denied",
                    "Android denial cancels waiting session with permission_denied");

                // 7. Active route invalidation (default playback switches to Steam Mic) stops session
                var prep4 = session.PrepareSession(1, "11111111-1111-1111-1111-111111111111", null, (fp, tok) => true);
                Check(prep4.Accepted && session.SessionState == "waiting", "fourth session armed for route invalidation check");
                defaults = new[] { steamMicRender, null, null, null, null, null };
                session.ValidateActiveRoute();
                Check(session.SessionState == "off" && session.LastErrorCode == "route_conflict" && remoteStops >= 1,
                    "ValidateActiveRoute stops session and notifies Android when default playback conflicts");
            }
            finally
            {
                stopServer = true;
                server.Stop();
            }
        }
    }

    private static void TestControlPanelRoutesAndDiagnostics(string lab, string addonDllPath, int apiPort)
    {
        // Prepare isolated app dir with installed mic addon receipt + manifest + dll
        string appDir = Path.Combine(lab, "panel-app");
        string micDir = Path.Combine(appDir, "virtual-mic");
        Directory.CreateDirectory(micDir);
        string dllDest = Path.Combine(micDir, "TabletDisplay.MicAddon.dll");
        File.Copy(addonDllPath, dllDest, true);
        string dllSha;
        using (var s = File.OpenRead(dllDest))
        using (var sha = SHA256.Create())
            dllSha = BitConverter.ToString(sha.ComputeHash(s)).Replace("-", "");

        var json = new JavaScriptSerializer();
        File.WriteAllText(Path.Combine(micDir, "manifest.json"), json.Serialize(new
        {
            id = "tablet-display-virtual-mic",
            schemaVersion = 1,
            arch = "x64",
            version = "0.1.0",
            minPanelVersion = "0.4.1",
            maxPanelVersion = AppVersion.Number,
            abiVersion = 1,
            wireVersion = 1,
            files = new[] { new { path = "TabletDisplay.MicAddon.dll", sha256 = dllSha } }
        }), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(appDir, "virtual-mic-addon.json"), json.Serialize(new
        {
            id = "tablet-display-virtual-mic",
            version = "0.1.0",
            sha256 = dllSha,
            owner = "XIA020/screen-extension"
        }), new UTF8Encoding(false));

        string dataDir = Path.Combine(lab, "panel-mic-data");
        const string sentinelEndpointId = "{0.0.0.00000000}.{77777777-8888-9999-aaaa-bbbbbbbbbbbb}";
        const string sentinelCapId = "{0.0.1.00000000}.{77777777-8888-9999-aaaa-cccccccccccc}";
        const string sentinelFriendly = "SECRET_USER_MIC_NAME_DO_NOT_LEAK";
        var mockEndpoints = new[]
        {
            new AudioDefaultEndpoints.Endpoint(sentinelEndpointId, 0, "Steam Streaming Microphone", "Render", "SECRET_INST_PATH", "{c-sentinel}", sentinelFriendly),
            new AudioDefaultEndpoints.Endpoint(sentinelCapId, 1, "Steam Streaming Microphone", "Capture", "SECRET_INST_PATH_2", "{c-sentinel}", sentinelFriendly)
        };
        var mockDefaults = new[] { "{0.0.0.00000000}.{99999999-9999-9999-9999-999999999999}", null, null, null, null, null };

        // Instantiate CameraPreview via FormatterServices and attach real ControlPanel on isolated port
        var owner = (CameraPreview)FormatterServices.GetUninitializedObject(typeof(CameraPreview));
        typeof(CameraPreview).GetField("controlLock", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(owner, new object());
        typeof(CameraPreview).GetField("sessions", BindingFlags.NonPublic | BindingFlags.Instance)
            .SetValue(owner, Array.CreateInstance(typeof(CameraPreview).GetNestedType("ControlSession", BindingFlags.NonPublic), 2));
        typeof(CameraPreview).GetField("primaryAddress", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(owner, IPAddress.Loopback);
        typeof(CameraPreview).GetProperty("CameraAddon", BindingFlags.NonPublic | BindingFlags.Instance)
            .SetValue(owner, new CameraAddonManager(appDir), null);

        MicReturnSession micSession = null;
        var micManager = new MicAddonManager(appDir, new Uri("http://127.0.0.1:9/"), lab, (a, s) => { }, () => { },
            () => micSession == null || !micSession.IsBusyOrActive);
        micSession = new MicReturnSession(
            micManager,
            dataDir,
            () => mockEndpoints,
            () => mockDefaults,
            () => new string[0],
            pair => new MicReturnSession.OutputProbe { FormatVerified = true },
            (pair, gain, fault) => new MemoryOutputSink(),
            slot => { },
            MicReturnSession.CreateEphemeralSelfSignedCertificate);
        typeof(CameraPreview).GetProperty("MicAddon", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(owner, micManager, null);
        typeof(CameraPreview).GetProperty("MicReturn", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(owner, micSession, null);

        Check(micManager.Ready && micManager.InstalledVersion == "0.1.0",
            "MicAddonManager verifies receipt, manifest, panel range and DLL SHA-256");

        using (var panel = new ControlPanel(owner))
        using (micSession)
        {
            // Keep offline mic HTTP checks isolated from live host displays and adapters on Dispose().
            panel.RemoveOrphanedTargetsFixture = (retained, canApply, prep, rec) => 0;
            panel.MttAdapterTaskFixture = enable => false;
            panel.ExitScriptFixture = (arguments, timeoutMs) => { };
            panel.HasSecondaryRuntimeFixture = () => false;
            panel.HasPrimaryIdentityFixture = () => false;
            panel.DisconnectFixture = (slot, id, session) => false;
            string key = panel.PageUrl.Substring(panel.PageUrl.IndexOf("key=", StringComparison.Ordinal) + 4);
            string origin = "http://127.0.0.1:" + apiPort;

            // 1. Auth guard: missing key -> 403
            Check(HttpStatus("GET", origin + "/mic-addon", null) == 403, "GET /mic-addon without key returns 403");
            // 2. Auth guard: POST without Origin -> 403
            Check(HttpStatus("POST", origin + "/mic/session?key=" + key + "&action=stop", null) == 403,
                "POST /mic/session without Origin returns 403");
            Check(HttpStatus("POST", origin + "/mic/session?key=" + key + "&action=stop", "http://evil.example") == 403,
                "POST /mic/session with foreign Origin returns 403");
            Check(HttpStatus("POST", origin + "/mic-addon/uninstall?key=" + key, null) == 403,
                "POST /mic-addon/uninstall without Origin returns 403");

            // 3. Authorized GET /mic-addon succeeds
            string micBody;
            Check(HttpStatus("GET", origin + "/mic-addon?key=" + key, origin, out micBody) == 200 &&
                micBody.Contains("\"packageState\":\"installed\""),
                "GET /mic-addon with valid key returns installed status");

            // 4. Select preferred default device & endpoint persists to disk
            string selectBody;
            Check(HttpStatus("POST", origin + "/mic/session?key=" + key + "&action=select&screen=2&deviceId=aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee&endpoint=" + Uri.EscapeDataString("steam-streaming-microphone:{c-sentinel}"),
                origin, out selectBody) == 200,
                "POST /mic/session?action=select saves preferred source & virtual mic endpoint");
            Check(File.Exists(Path.Combine(dataDir, "mic-addon-settings.json")),
                "preferred mic device settings persisted on disk");

            // Reload fresh MicReturnSession against same dataDir to verify persistence
            using (var reloaded = new MicReturnSession(micManager, dataDir, () => mockEndpoints, () => mockDefaults, () => new string[0], null, null, null, null))
            {
                var prefs = reloaded.GetPreferencesSnapshot();
                Check(prefs.PreferredSlot == 2 && prefs.PreferredSourceDeviceId == "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee" &&
                    prefs.PreferredEndpointPairId == "steam-streaming-microphone:{c-sentinel}",
                    "reloaded MicReturnSession remembers preferred source device and default virtual mic");
            }

            // 5. Gain adjustment route
            Check(HttpStatus("POST", origin + "/mic/session?key=" + key + "&action=gain&gainDb=6", origin) == 200 &&
                Math.Abs(micSession.GainDb - 6.0) < 0.01,
                "POST /mic/session?action=gain updates and persists gainDb");

            // 6. Uninstall mutual exclusion while session is waiting/active
            var prepActive = micSession.PrepareSession(1, "11111111-1111-1111-1111-111111111111", null, (fp, tok) => true);
            Check(prepActive.Accepted, "session armed before uninstall mutex check");
            Check(HttpStatus("POST", origin + "/mic-addon/uninstall?key=" + key, origin) == 409,
                "POST /mic-addon/uninstall rejected (409) while mic session is active/waiting");
            Check(HttpStatus("POST", origin + "/mic/session?key=" + key + "&action=stop", origin) == 200 &&
                micSession.SessionState == "off",
                "POST /mic/session?action=stop stops waiting session");

            // 7. Diagnostic JSON strict whitelist & zero PII/secret leakage
            string diagJson;
            Check(HttpStatus("GET", origin + "/diagnostics?key=" + key, origin, out diagJson) == 200,
                "GET /diagnostics returns 200 with micAddon section");
            var diagObj = json.Deserialize<Dictionary<string, object>>(diagJson);
            var micDiag = diagObj["micAddon"] as Dictionary<string, object>;
            Check(micDiag != null, "diagnostics JSON contains micAddon object");
            var allowedKeys = new HashSet<string>(new[]
            {
                "schemaVersion", "packageState", "addonVersion", "wireVersion", "sessionState",
                "activeSlot", "endpointKind", "formatVerified", "defaultRenderConflict",
                "followConflict", "framesReceived", "framesDropped", "underruns", "queueMs", "lastErrorCode"
            });
            Check(micDiag.Keys.All(k => allowedKeys.Contains(k)) && micDiag.Keys.Count == allowedKeys.Count,
                "diagnostics micAddon keys match strict 15-field whitelist");
            Check(!diagJson.Contains(sentinelEndpointId) && !diagJson.Contains(sentinelCapId) &&
                !diagJson.Contains(sentinelFriendly) && !diagJson.Contains("SECRET_INST_PATH") &&
                !diagJson.Contains(key),
                "diagnostics JSON leaks zero raw endpoint IDs, device names, instance paths, or tokens");
        }
    }

    private static int HttpStatus(string method, string url, string origin)
    {
        string ignored;
        return HttpStatus(method, url, origin, out ignored);
    }

    private static int HttpStatus(string method, string url, string origin, out string body)
    {
        body = "";
        var req = (HttpWebRequest)WebRequest.Create(url);
        req.Method = method;
        req.Proxy = null;
        if (origin != null) req.Headers["Origin"] = origin;
        if (method == "POST") req.ContentLength = 0;
        try
        {
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var reader = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            {
                body = reader.ReadToEnd();
                return (int)resp.StatusCode;
            }
        }
        catch (WebException ex)
        {
            var resp = ex.Response as HttpWebResponse;
            if (resp == null) throw;
            using (resp)
            using (var reader = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            {
                body = reader.ReadToEnd();
                return (int)resp.StatusCode;
            }
        }
    }
}
