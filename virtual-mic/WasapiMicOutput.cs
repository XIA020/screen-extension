using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;

[assembly: AssemblyTitle("TabletDisplay Virtual Microphone Add-on")]
[assembly: AssemblyProduct("TabletDisplay")]
[assembly: AssemblyVersion("0.1.0.0")]
[assembly: AssemblyFileVersion("0.1.0.0")]
[assembly: AssemblyInformationalVersion("0.1.0")]

namespace TabletDisplay.MicAddon
{
    public sealed class MicProbeResult
    {
        public bool FormatVerified { get; set; }
        public string ErrorCode { get; set; }
        public int RenderSampleRate { get; set; }
        public int RenderChannels { get; set; }
        public int RenderBitsPerSample { get; set; }
        public bool RenderIsFloat { get; set; }
        public int CaptureSampleRate { get; set; }
        public int CaptureChannels { get; set; }
        public int CaptureBitsPerSample { get; set; }
        public bool CaptureIsFloat { get; set; }
        public bool OtherActiveAudioSession { get; set; }
    }

    public sealed class MicOutputStats
    {
        public long FramesWritten { get; set; }
        public long FramesDropped { get; set; }
        public long Underruns { get; set; }
        public int QueueMs { get; set; }
        public bool Active { get; set; }
        public string LastErrorCode { get; set; }
    }

    public interface IMicOutputSink : IDisposable
    {
        void EnqueuePcm16Mono(byte[] frameBytes);
        void SetGainDb(double gainDb);
        void ClearQueue();
        void Stop();
        MicOutputStats Snapshot();
    }

    /// <summary>
    /// Bounded jitter/ring buffer, digital gain with saturation clipping,
    /// mono-to-stereo expansion, and underrun silence generator.
    /// Shared by both real WASAPI rendering and offline deterministic tests.
    /// </summary>
    public sealed class MicAudioEngine
    {
        public const int SampleRate = 48000;
        public const int FrameSamples = 480;
        public const int FrameBytes = FrameSamples * 2;
        public const int FrameDurationMs = 10;
        public const int PrebufferFrames = 2;
        public const int MaxQueueFrames = 6;
        public const int UnderrunTimeoutMs = 1000;
        public const double MinGainDb = -12.0;
        public const double MaxGainDb = 12.0;

        private readonly object sync = new object();
        private readonly Queue<short[]> queue = new Queue<short[]>();
        private double gainDb;
        private double linearGain = 1.0;
        private bool prebufferMet;
        private bool stopped;
        private long framesWritten;
        private long framesDropped;
        private long underruns;
        private int consecutiveUnderrunMs;

        public double GainDb
        {
            get { lock (sync) return gainDb; }
        }

        public void SetGainDb(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) value = 0.0;
            if (value < MinGainDb) value = MinGainDb;
            if (value > MaxGainDb) value = MaxGainDb;
            double factor = Math.Pow(10.0, value / 20.0);
            lock (sync)
            {
                gainDb = value;
                linearGain = factor;
            }
        }

        public void EnqueuePcm16Mono(byte[] frameBytes)
        {
            if (frameBytes == null || frameBytes.Length != FrameBytes)
                throw new ArgumentException("PCM frame must be 960 bytes (480 samples s16le mono).");

            var samples = new short[FrameSamples];
            for (int i = 0; i < FrameSamples; i++)
                samples[i] = (short)(frameBytes[i * 2] | (frameBytes[i * 2 + 1] << 8));

            lock (sync)
            {
                if (stopped) return;
                while (queue.Count >= MaxQueueFrames)
                {
                    short[] dropped = queue.Dequeue();
                    Array.Clear(dropped, 0, dropped.Length);
                    framesDropped++;
                }
                queue.Enqueue(samples);
                consecutiveUnderrunMs = 0;
                if (!prebufferMet && queue.Count >= PrebufferFrames)
                    prebufferMet = true;
            }
        }

        public short[] DequeueProcessedMonoFrame(out bool timedOut)
        {
            timedOut = false;
            short[] raw;
            double gain;
            lock (sync)
            {
                if (stopped) return new short[FrameSamples];
                if (!prebufferMet || queue.Count == 0)
                {
                    underruns++;
                    consecutiveUnderrunMs += FrameDurationMs;
                    if (consecutiveUnderrunMs >= UnderrunTimeoutMs) timedOut = true;
                    return new short[FrameSamples];
                }
                raw = queue.Dequeue();
                gain = linearGain;
                framesWritten++;
                consecutiveUnderrunMs = 0;
            }

            var output = new short[FrameSamples];
            for (int i = 0; i < FrameSamples; i++)
                output[i] = ApplyGainAndClip(raw[i], gain);
            Array.Clear(raw, 0, raw.Length);
            return output;
        }

        public static short ApplyGainAndClip(short sample, double linearGain)
        {
            double scaled = Math.Round(sample * linearGain);
            if (scaled > short.MaxValue) return short.MaxValue;
            if (scaled < short.MinValue) return short.MinValue;
            return (short)scaled;
        }

        public static byte[] EncodeTargetFrame(short[] monoSamples, int channels, int bitsPerSample, bool isFloat)
        {
            if (monoSamples == null) throw new ArgumentNullException("monoSamples");
            if (channels != 1 && channels != 2) throw new ArgumentOutOfRangeException("channels");
            int bytesPerSample = bitsPerSample / 8;
            var result = new byte[monoSamples.Length * channels * bytesPerSample];
            int offset = 0;
            for (int i = 0; i < monoSamples.Length; i++)
            {
                short s = monoSamples[i];
                for (int ch = 0; ch < channels; ch++)
                {
                    if (isFloat && bitsPerSample == 32)
                    {
                        float f = s / 32768.0f;
                        if (f > 1.0f) f = 1.0f;
                        if (f < -1.0f) f = -1.0f;
                        byte[] fb = BitConverter.GetBytes(f);
                        Buffer.BlockCopy(fb, 0, result, offset, 4);
                        offset += 4;
                    }
                    else if (!isFloat && bitsPerSample == 32)
                    {
                        int v = ((int)s) << 16;
                        result[offset++] = (byte)(v & 0xFF);
                        result[offset++] = (byte)((v >> 8) & 0xFF);
                        result[offset++] = (byte)((v >> 16) & 0xFF);
                        result[offset++] = (byte)((v >> 24) & 0xFF);
                    }
                    else if (!isFloat && bitsPerSample == 16)
                    {
                        result[offset++] = (byte)(s & 0xFF);
                        result[offset++] = (byte)((s >> 8) & 0xFF);
                    }
                    else
                    {
                        throw new NotSupportedException("Unsupported target audio format.");
                    }
                }
            }
            return result;
        }

        public void Clear()
        {
            lock (sync)
            {
                while (queue.Count > 0)
                {
                    short[] dropped = queue.Dequeue();
                    Array.Clear(dropped, 0, dropped.Length);
                }
                prebufferMet = false;
                consecutiveUnderrunMs = 0;
            }
        }

        public void Stop()
        {
            lock (sync)
            {
                stopped = true;
                while (queue.Count > 0)
                {
                    short[] dropped = queue.Dequeue();
                    Array.Clear(dropped, 0, dropped.Length);
                }
                prebufferMet = false;
                consecutiveUnderrunMs = 0;
            }
        }

        public MicOutputStats Snapshot(string lastErrorCode)
        {
            lock (sync)
            {
                return new MicOutputStats
                {
                    FramesWritten = framesWritten,
                    FramesDropped = framesDropped,
                    Underruns = underruns,
                    QueueMs = queue.Count * FrameDurationMs,
                    Active = !stopped,
                    LastErrorCode = lastErrorCode
                };
            }
        }
    }

    public sealed class WasapiMicOutput : IMicOutputSink
    {
        public const int AbiVersion = 1;
        public const int WireVersion = 1;

        private readonly MicAudioEngine engine = new MicAudioEngine();
        private readonly string renderEndpointId;
        private readonly string captureEndpointId;
        private readonly string endpointKind;
        private readonly Action<string> onFault;
        private readonly ManualResetEventSlim stopEvent = new ManualResetEventSlim(false);
        private readonly object lifecycleLock = new object();
        private Thread renderThread;
        private volatile bool disposed;
        private volatile string lastErrorCode;

        private WasapiMicOutput(string renderEndpointId, string captureEndpointId, string endpointKind, Action<string> onFault)
        {
            this.renderEndpointId = renderEndpointId;
            this.captureEndpointId = captureEndpointId;
            this.endpointKind = endpointKind;
            this.onFault = onFault;
        }

        public static MicProbeResult ValidateFormats(
            string endpointKind,
            int renderRate, int renderChannels, int renderBits, bool renderFloat,
            int captureRate, int captureChannels, int captureBits, bool captureFloat,
            bool otherActiveSession)
        {
            var result = new MicProbeResult
            {
                RenderSampleRate = renderRate,
                RenderChannels = renderChannels,
                RenderBitsPerSample = renderBits,
                RenderIsFloat = renderFloat,
                CaptureSampleRate = captureRate,
                CaptureChannels = captureChannels,
                CaptureBitsPerSample = captureBits,
                CaptureIsFloat = captureFloat,
                OtherActiveAudioSession = otherActiveSession
            };

            if (otherActiveSession)
            {
                result.FormatVerified = false;
                result.ErrorCode = "route_conflict";
                return result;
            }

            bool supportedRenderEncoding = (renderFloat && renderBits == 32) || (!renderFloat && (renderBits == 16 || renderBits == 32));
            if (renderRate != MicAudioEngine.SampleRate || (renderChannels != 1 && renderChannels != 2) || !supportedRenderEncoding)
            {
                result.FormatVerified = false;
                result.ErrorCode = "format_mismatch";
                return result;
            }

            if (string.Equals(endpointKind, "steam-streaming-microphone", StringComparison.OrdinalIgnoreCase))
            {
                // Valve Steam Streaming Microphone copies raw ring bytes without resampling:
                // render and capture must match stereo 48 kHz and identical container bit depth.
                bool steamGeometryOk = renderChannels == 2 &&
                    captureRate == MicAudioEngine.SampleRate &&
                    captureChannels == 2 &&
                    renderBits == captureBits &&
                    (renderBits == 32 || renderBits == 16);
                if (!steamGeometryOk)
                {
                    result.FormatVerified = false;
                    result.ErrorCode = "format_mismatch";
                    return result;
                }
            }

            result.FormatVerified = true;
            result.ErrorCode = null;
            return result;
        }

        public static MicProbeResult ProbeEndpoint(string renderEndpointId, string captureEndpointId, string endpointKind)
        {
            if (string.IsNullOrWhiteSpace(renderEndpointId) || string.IsNullOrWhiteSpace(captureEndpointId))
                return new MicProbeResult { FormatVerified = false, ErrorCode = "driver_missing" };

            try
            {
                FormatInfo renderFmt = ReadMixFormat(renderEndpointId);
                FormatInfo captureFmt = ReadMixFormat(captureEndpointId);
                bool otherActive = HasOtherActiveRenderSession(renderEndpointId);
                return ValidateFormats(
                    endpointKind,
                    renderFmt.SampleRate, renderFmt.Channels, renderFmt.BitsPerSample, renderFmt.IsFloat,
                    captureFmt.SampleRate, captureFmt.Channels, captureFmt.BitsPerSample, captureFmt.IsFloat,
                    otherActive);
            }
            catch (COMException)
            {
                return new MicProbeResult { FormatVerified = false, ErrorCode = "device_invalidated" };
            }
        }

        public static WasapiMicOutput Open(string renderEndpointId, string captureEndpointId, string endpointKind, double initialGainDb, Action<string> onFault)
        {
            var probe = ProbeEndpoint(renderEndpointId, captureEndpointId, endpointKind);
            if (!probe.FormatVerified)
                throw new InvalidOperationException(probe.ErrorCode ?? "format_mismatch");

            var output = new WasapiMicOutput(renderEndpointId, captureEndpointId, endpointKind, onFault);
            output.engine.SetGainDb(initialGainDb);
            output.Start();
            return output;
        }

        private void Start()
        {
            lock (lifecycleLock)
            {
                if (disposed) throw new ObjectDisposedException("WasapiMicOutput");
                renderThread = new Thread(RenderLoop)
                {
                    IsBackground = true,
                    Name = "TabletDisplay-MicRender"
                };
                renderThread.SetApartmentState(ApartmentState.MTA);
                renderThread.Start();
            }
        }

        public void EnqueuePcm16Mono(byte[] frameBytes)
        {
            if (disposed) return;
            engine.EnqueuePcm16Mono(frameBytes);
        }

        public void SetGainDb(double gainDb)
        {
            engine.SetGainDb(gainDb);
        }

        public void ClearQueue()
        {
            engine.Clear();
        }

        public void Stop()
        {
            engine.Stop();
            stopEvent.Set();
            Thread thread;
            lock (lifecycleLock) thread = renderThread;
            if (thread != null && thread.IsAlive && thread != Thread.CurrentThread)
                thread.Join(1500);
        }

        public MicOutputStats Snapshot()
        {
            return engine.Snapshot(lastErrorCode);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            Stop();
            stopEvent.Dispose();
        }

        private void RenderLoop()
        {
            IMMDeviceEnumerator enumerator = null;
            IMMDevice device = null;
            IAudioClient client = null;
            IAudioRenderClient renderClient = null;
            IntPtr formatPtr = IntPtr.Zero;
            IntPtr waitHandle = IntPtr.Zero;

            try
            {
                enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                Marshal.ThrowExceptionForHR(enumerator.GetDevice(renderEndpointId, out device));
                uint state;
                Marshal.ThrowExceptionForHR(device.GetState(out state));
                if (state != 1)
                {
                    Fail("device_invalidated");
                    return;
                }

                Guid iidAudioClient = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
                IntPtr clientPtr;
                Marshal.ThrowExceptionForHR(device.Activate(ref iidAudioClient, 23, IntPtr.Zero, out clientPtr));
                client = (IAudioClient)Marshal.GetObjectForIUnknown(clientPtr);
                Marshal.Release(clientPtr);

                Marshal.ThrowExceptionForHR(client.GetMixFormat(out formatPtr));
                FormatInfo fmt = ParseWaveFormat(formatPtr);
                if (fmt.SampleRate != MicAudioEngine.SampleRate || (fmt.Channels != 1 && fmt.Channels != 2))
                {
                    Fail("format_mismatch");
                    return;
                }

                const int AUDCLNT_SHAREMODE_SHARED = 0;
                const uint AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000;
                long bufferDuration = 40 * 10000; // 40 ms in 100-ns units
                Marshal.ThrowExceptionForHR(client.Initialize(AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_EVENTCALLBACK, bufferDuration, 0, formatPtr, Guid.Empty));

                waitHandle = CreateEvent(IntPtr.Zero, false, false, null);
                if (waitHandle == IntPtr.Zero)
                {
                    Fail("device_invalidated");
                    return;
                }
                Marshal.ThrowExceptionForHR(client.SetEventHandle(waitHandle));

                uint bufferFrames;
                Marshal.ThrowExceptionForHR(client.GetBufferSize(out bufferFrames));

                Guid iidRenderClient = new Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
                IntPtr renderPtr;
                Marshal.ThrowExceptionForHR(client.GetService(ref iidRenderClient, out renderPtr));
                renderClient = (IAudioRenderClient)Marshal.GetObjectForIUnknown(renderPtr);
                Marshal.Release(renderPtr);

                Marshal.ThrowExceptionForHR(client.Start());

                byte[] pendingBytes = new byte[0];
                int pendingOffset = 0;
                int bytesPerFrame = fmt.Channels * (fmt.BitsPerSample / 8);

                while (!stopEvent.IsSet && !disposed)
                {
                    uint wait = WaitForSingleObject(waitHandle, 50);
                    if (stopEvent.IsSet || disposed) break;
                    if (wait != 0 && wait != 0x00000102) // WAIT_OBJECT_0 or WAIT_TIMEOUT
                    {
                        Fail("device_invalidated");
                        break;
                    }

                    uint padding;
                    int hr = client.GetCurrentPadding(out padding);
                    if (hr < 0)
                    {
                        Fail("device_invalidated");
                        break;
                    }
                    uint available = bufferFrames > padding ? bufferFrames - padding : 0;
                    if (available == 0) continue;

                    IntPtr dest;
                    hr = renderClient.GetBuffer(available, out dest);
                    if (hr < 0)
                    {
                        Fail("device_invalidated");
                        break;
                    }

                    int neededBytes = (int)available * bytesPerFrame;
                    var chunk = new byte[neededBytes];
                    int written = 0;
                    bool timedOut = false;

                    while (written < neededBytes && !stopEvent.IsSet)
                    {
                        if (pendingOffset >= pendingBytes.Length)
                        {
                            bool frameTimeout;
                            short[] mono = engine.DequeueProcessedMonoFrame(out frameTimeout);
                            if (frameTimeout) timedOut = true;
                            pendingBytes = MicAudioEngine.EncodeTargetFrame(mono, fmt.Channels, fmt.BitsPerSample, fmt.IsFloat);
                            pendingOffset = 0;
                        }
                        int take = Math.Min(neededBytes - written, pendingBytes.Length - pendingOffset);
                        Buffer.BlockCopy(pendingBytes, pendingOffset, chunk, written, take);
                        pendingOffset += take;
                        written += take;
                    }

                    Marshal.Copy(chunk, 0, dest, neededBytes);
                    Array.Clear(chunk, 0, chunk.Length);
                    hr = renderClient.ReleaseBuffer(available, 0);
                    if (hr < 0)
                    {
                        Fail("device_invalidated");
                        break;
                    }
                    if (timedOut)
                    {
                        Fail("underrun_timeout");
                        break;
                    }
                }
            }
            catch (COMException)
            {
                Fail("device_invalidated");
            }
            catch (Exception)
            {
                Fail("device_invalidated");
            }
            finally
            {
                engine.Clear();
                if (client != null)
                {
                    try { client.Stop(); }
                    catch (COMException) { }
                    Marshal.ReleaseComObject(client);
                }
                if (renderClient != null) Marshal.ReleaseComObject(renderClient);
                if (formatPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(formatPtr);
                if (waitHandle != IntPtr.Zero) CloseHandle(waitHandle);
                if (device != null) Marshal.ReleaseComObject(device);
                if (enumerator != null) Marshal.ReleaseComObject(enumerator);
            }
        }

        private void Fail(string errorCode)
        {
            lastErrorCode = errorCode;
            engine.Stop();
            if (onFault != null && !disposed)
            {
                try { onFault(errorCode); }
                catch (Exception) { }
            }
        }

        private struct FormatInfo
        {
            public int SampleRate;
            public int Channels;
            public int BitsPerSample;
            public bool IsFloat;
        }

        private static FormatInfo ReadMixFormat(string endpointId)
        {
            IMMDeviceEnumerator enumerator = null;
            IMMDevice device = null;
            IAudioClient client = null;
            IntPtr formatPtr = IntPtr.Zero;
            try
            {
                enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                Marshal.ThrowExceptionForHR(enumerator.GetDevice(endpointId, out device));
                uint state;
                Marshal.ThrowExceptionForHR(device.GetState(out state));
                if (state != 1) throw new COMException("Endpoint not active", unchecked((int)0x88890004));
                Guid iidAudioClient = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
                IntPtr clientPtr;
                Marshal.ThrowExceptionForHR(device.Activate(ref iidAudioClient, 23, IntPtr.Zero, out clientPtr));
                client = (IAudioClient)Marshal.GetObjectForIUnknown(clientPtr);
                Marshal.Release(clientPtr);
                Marshal.ThrowExceptionForHR(client.GetMixFormat(out formatPtr));
                return ParseWaveFormat(formatPtr);
            }
            finally
            {
                if (formatPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(formatPtr);
                if (client != null) Marshal.ReleaseComObject(client);
                if (device != null) Marshal.ReleaseComObject(device);
                if (enumerator != null) Marshal.ReleaseComObject(enumerator);
            }
        }

        private static bool HasOtherActiveRenderSession(string endpointId)
        {
            IMMDeviceEnumerator enumerator = null;
            IMMDevice device = null;
            IAudioSessionManager2 manager = null;
            IAudioSessionEnumerator sessions = null;
            try
            {
                int currentPid = Process.GetCurrentProcess().Id;
                enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                if (enumerator.GetDevice(endpointId, out device) < 0 || device == null) return false;
                Guid iidSessionManager2 = new Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
                IntPtr mgrPtr;
                if (device.Activate(ref iidSessionManager2, 23, IntPtr.Zero, out mgrPtr) < 0 || mgrPtr == IntPtr.Zero) return false;
                manager = (IAudioSessionManager2)Marshal.GetObjectForIUnknown(mgrPtr);
                Marshal.Release(mgrPtr);
                if (manager.GetSessionEnumerator(out sessions) < 0 || sessions == null) return false;
                int count;
                if (sessions.GetCount(out count) < 0) return false;
                for (int i = 0; i < count; i++)
                {
                    IAudioSessionControl control;
                    if (sessions.GetSession(i, out control) < 0 || control == null) continue;
                    try
                    {
                        int sessionState;
                        if (control.GetState(out sessionState) == 0 && sessionState == 1)
                        {
                            var control2 = control as IAudioSessionControl2;
                            if (control2 != null)
                            {
                                uint pid;
                                if (control2.GetProcessId(out pid) == 0 && pid != 0 && (int)pid != currentPid)
                                    return true;
                            }
                        }
                    }
                    finally { Marshal.ReleaseComObject(control); }
                }
                return false;
            }
            catch (COMException) { return false; }
            finally
            {
                if (sessions != null) Marshal.ReleaseComObject(sessions);
                if (manager != null) Marshal.ReleaseComObject(manager);
                if (device != null) Marshal.ReleaseComObject(device);
                if (enumerator != null) Marshal.ReleaseComObject(enumerator);
            }
        }

        private static FormatInfo ParseWaveFormat(IntPtr ptr)
        {
            ushort formatTag = (ushort)Marshal.ReadInt16(ptr, 0);
            ushort channels = (ushort)Marshal.ReadInt16(ptr, 2);
            int sampleRate = Marshal.ReadInt32(ptr, 4);
            ushort bits = (ushort)Marshal.ReadInt16(ptr, 14);
            ushort cbSize = (ushort)Marshal.ReadInt16(ptr, 16);
            bool isFloat = formatTag == 3; // WAVE_FORMAT_IEEE_FLOAT
            if (formatTag == 0xFFFE && cbSize >= 22) // WAVE_FORMAT_EXTENSIBLE
            {
                var subFormatBytes = new byte[16];
                Marshal.Copy(new IntPtr(ptr.ToInt64() + 24), subFormatBytes, 0, 16);
                Guid subFormat = new Guid(subFormatBytes);
                Guid ieeeFloat = new Guid("00000003-0000-0010-8000-00aa00389b71");
                Guid pcm = new Guid("00000001-0000-0010-8000-00aa00389b71");
                if (subFormat == ieeeFloat) isFloat = true;
                else if (subFormat == pcm) isFloat = false;
                else return new FormatInfo { SampleRate = 0 };
            }
            return new FormatInfo
            {
                SampleRate = sampleRate,
                Channels = channels,
                BitsPerSample = bits,
                IsFloat = isFloat
            };
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateEvent(IntPtr attributes, bool manualReset, bool initialState, string name);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumeratorCom { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int dataFlow, uint stateMask, out IntPtr devices);
            [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
            [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, uint clsCtx, IntPtr activationParams, out IntPtr instance);
            [PreserveSig] int OpenPropertyStore(uint access, out IntPtr store);
            [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
            [PreserveSig] int GetState(out uint state);
        }

        [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioClient
        {
            [PreserveSig] int Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity, IntPtr format, [MarshalAs(UnmanagedType.LPStruct)] Guid audioSessionGuid);
            [PreserveSig] int GetBufferSize(out uint bufferFrameCount);
            [PreserveSig] int GetStreamLatency(out long latency);
            [PreserveSig] int GetCurrentPadding(out uint padding);
            [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closestMatch);
            [PreserveSig] int GetMixFormat(out IntPtr deviceFormat);
            [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minPeriod);
            [PreserveSig] int Start();
            [PreserveSig] int Stop();
            [PreserveSig] int Reset();
            [PreserveSig] int SetEventHandle(IntPtr eventHandle);
            [PreserveSig] int GetService(ref Guid riid, out IntPtr service);
        }

        [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioRenderClient
        {
            [PreserveSig] int GetBuffer(uint numFramesRequested, out IntPtr data);
            [PreserveSig] int ReleaseBuffer(uint numFramesWritten, uint flags);
        }

        [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionManager2
        {
            [PreserveSig] int GetAudioSessionControl(IntPtr audioSessionGuid, uint streamFlags, out IntPtr control);
            [PreserveSig] int GetSimpleAudioVolume(IntPtr audioSessionGuid, uint streamFlags, out IntPtr volume);
            [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessionList);
        }

        [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionEnumerator
        {
            [PreserveSig] int GetCount(out int sessionCount);
            [PreserveSig] int GetSession(int sessionIndex, out IAudioSessionControl session);
        }

        [ComImport, Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionControl
        {
            [PreserveSig] int GetState(out int state);
        }

        [ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionControl2
        {
            [PreserveSig] int GetState(out int state);
            [PreserveSig] int GetDisplayName(out IntPtr name);
            [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
            [PreserveSig] int GetIconPath(out IntPtr path);
            [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);
            [PreserveSig] int GetGroupingParam(out Guid groupingParam);
            [PreserveSig] int SetGroupingParam(ref Guid overrideValue, ref Guid eventContext);
            [PreserveSig] int RegisterAudioSessionNotification(IntPtr client);
            [PreserveSig] int UnregisterAudioSessionNotification(IntPtr client);
            [PreserveSig] int GetSessionIdentifier(out IntPtr id);
            [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr id);
            [PreserveSig] int GetProcessId(out uint processId);
        }
    }
}
