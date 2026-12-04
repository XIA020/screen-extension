using System;
using System.Drawing;
using System.Diagnostics;
using System.Text;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Windows.Forms;

internal sealed class CameraPreview : Form
{
    private const string OpenDevicesEvent = @"Local\TabletDisplay.OpenDevices";
    private readonly TcpListener listener;
    internal int CompanionPort { get; private set; }
    private readonly IPAddress primaryAddress;
    private TcpListener frameListener;
    private byte[] latestJpeg;
    private readonly object cameraHostLock = new object();
    private int cameraHostRequested;
    internal CameraAddonManager CameraAddon { get; private set; }
    internal MicAddonManager MicAddon { get; private set; }
    internal MicReturnSession MicReturn { get; private set; }
    private Process cameraHost;
    private bool connected;
    private int cameraSlot, closingCameraSlot, pendingCameraSlot;
    private readonly ControlSession[] sessions = new ControlSession[2];
    private readonly object controlLock = new object();
    private int receiveClients;
    private volatile bool disposed;
    private ControlPanel panel;
    private volatile int startupState;
    private volatile string startupMessage;
    public bool StartupPending { get { return startupState == 1; } }
    public bool StartupFailed { get { return startupState == 2; } }
    public string StartupMessage { get { return startupMessage; } }
    public string LocalAddress { get { return primaryAddress.ToString(); } }

    internal sealed class StreamMode
    {
        public readonly int Width, Height, Fps;
        public StreamMode(int width, int height, int fps)
        {
            Width = width;
            Height = height;
            Fps = fps;
        }
    }

    private sealed class ControlSession
    {
        public TcpClient Client;
        public string Name, Id;
        public bool UsesUsbNetwork;
        public bool Remote, CanSwitch, Denied, CanDisconnect, CanSelectDisplay, CanMic;
        public bool? Trackpad, Audio, SavedAudio;
        public StreamMode Active, Saved;
        public NearbyDevices.Device ReconnectTarget;
    }

    internal sealed class DeviceState
    {
        public bool Available, Legacy, Enabled, Switchable, Receiving, Denied, CanDisconnect, CanSelectDisplay, CanMic;
        public bool UsesUsbNetwork;
        public string Name, Id;
        public bool? Trackpad, Audio, SavedAudio;
        public StreamMode Active, Saved;
        internal object Session;
        internal NearbyDevices.Device ReconnectTarget;
    }

    public DeviceState GetDeviceState(int slot)
    {
        lock (controlLock)
        {
            var session = sessions[slot - 1];
            return new DeviceState {
                Available = session != null && session.Remote,
                Legacy = session != null && !session.Remote,
                Name = session == null ? null : session.Name,
                Id = session == null ? null : session.Id,
                UsesUsbNetwork = session != null && session.UsesUsbNetwork,
                CanDisconnect = session != null && session.CanDisconnect,
                CanSelectDisplay = session != null && session.CanSelectDisplay,
                CanMic = session != null && session.CanMic,
                Enabled = cameraSlot == slot || pendingCameraSlot == slot,
                Switchable = session != null && session.CanSwitch,
                Receiving = (cameraSlot == slot || session != null && !session.Remote) && connected,
                Denied = session != null && session.Denied,
                Trackpad = session == null ? null : session.Trackpad,
                Audio = session == null ? null : session.Audio,
                SavedAudio = session == null ? null : session.SavedAudio,
                Active = session == null ? null : session.Active,
                Saved = session == null ? null : session.Saved,
                Session = session,
                ReconnectTarget = session == null ? null : session.ReconnectTarget
            };
        }
    }

    public bool CameraEnabled { get { lock (controlLock) return cameraSlot != 0 || pendingCameraSlot != 0; } }

    public byte[] GetFrame(int slot)
    {
        lock (controlLock)
        {
            return cameraSlot == slot || slot == 1 && sessions[0] != null && !sessions[0].Remote ? latestJpeg : null;
        }
    }

    public bool SetTrackpadMode(int slot, bool enabled)
    {
        lock (controlLock)
        {
            var session = sessions[slot - 1];
            return session != null && session.Trackpad.HasValue && Send(session, writer => {
                writer.Write((byte)5);
                writer.Write(enabled);
            });
        }
    }

    public bool SetAudioMode(int slot, bool enabled, object expectedSession = null)
    {
        lock (controlLock)
        {
            var session = sessions[slot - 1];
            return session != null && (expectedSession == null || ReferenceEquals(session, expectedSession)) &&
                session.SavedAudio.HasValue && Send(session, writer => {
                writer.Write((byte)6);
                writer.Write(enabled);
            });
        }
    }

    public bool Disconnect(int slot, string deviceId, object expectedSession = null)
    {
        lock (controlLock)
        {
            var session = sessions[slot - 1];
            return session != null && (expectedSession == null || ReferenceEquals(session, expectedSession)) &&
                session.CanDisconnect && session.Id == deviceId &&
                Send(session, writer => writer.Write((byte)7));
        }
    }

    public bool SelectDisplay(int slot, string deviceId, int index, object expectedSession = null)
    {
        lock (controlLock)
        {
            var session = sessions[slot - 1];
            return session != null && (expectedSession == null || ReferenceEquals(session, expectedSession)) && session.CanSelectDisplay && session.Id == deviceId &&
                index >= 0 && index <= 12 && Send(session, writer => {
                    writer.Write((byte)8);
                    writer.Write((byte)index);
                });
        }
    }

    public bool RequestMic(int slot, byte[] certFingerprint128, byte[] token128)
    {
        if (certFingerprint128 == null || certFingerprint128.Length != 16 || token128 == null || token128.Length != 16)
            return false;
        lock (controlLock)
        {
            var session = slot >= 1 && slot <= sessions.Length ? sessions[slot - 1] : null;
            return session != null && session.CanMic && Send(session, writer => {
                writer.Write((byte)9);
                writer.Write(certFingerprint128);
                writer.Write(token128);
            });
        }
    }

    public bool StopMicRequest(int slot)
    {
        lock (controlLock)
        {
            var session = slot >= 1 && slot <= sessions.Length ? sessions[slot - 1] : null;
            return session != null && session.CanMic && Send(session, writer => writer.Write((byte)10));
        }
    }

    public bool SetStreamMode(int slot, int width, int height, int fps)
    {
        lock (controlLock)
        {
            var session = sessions[slot - 1];
            return session != null && session.Active != null && Send(session, writer => {
                writer.Write((byte)4);
                writer.Write(IPAddress.HostToNetworkOrder(width));
                writer.Write(IPAddress.HostToNetworkOrder(height));
                writer.Write(IPAddress.HostToNetworkOrder(fps));
            });
        }
    }

    private static bool Send(ControlSession session, Action<BinaryWriter> write)
    {
        if (session == null || !session.Remote) return false;
        try
        {
            using (var writer = new BinaryWriter(session.Client.GetStream(), Encoding.UTF8, true)) write(writer);
            return true;
        }
        catch (IOException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (SocketException) { return false; }
    }

    private bool StartCamera(int slot)
    {
        var session = sessions[slot - 1];
        if (!Send(session, writer => writer.Write((byte)1))) return false;
        session.Denied = false;
        cameraSlot = slot;
        return true;
    }

    public bool SetCamera(int slot, int command)
    {
        lock (controlLock)
        {
            var session = sessions[slot - 1];
            if (session == null || !session.Remote || (!CameraAddon.Ready && command != 0 && command != 3)) return false;
            if (command == 2)
                return cameraSlot == slot && session.CanSwitch && Send(session, writer => writer.Write((byte)2));
            if (command == 1)
            {
                if (cameraSlot == slot || pendingCameraSlot == slot) return true;
                if (sessions[0] != null && !sessions[0].Remote) return false;
                if (cameraSlot == 0 && closingCameraSlot == 0) return StartCamera(slot);
                if (cameraSlot != 0)
                {
                    if (!Send(sessions[cameraSlot - 1], writer => writer.Write((byte)0))) return false;
                    closingCameraSlot = cameraSlot;
                    cameraSlot = 0;
                    ClearFrame();
                }
                session.Denied = false;
                pendingCameraSlot = slot;
                return true;
            }

            if (pendingCameraSlot == slot) pendingCameraSlot = 0;
            session.Denied = false;
            if (cameraSlot != slot) return true;
            if (!Send(session, writer => writer.Write((byte)command))) return false;
            closingCameraSlot = cameraSlot;
            cameraSlot = 0;
            ClearFrame();
            return true;
        }
    }

    public void StopCameras()
    {
        lock (controlLock)
        {
            pendingCameraSlot = 0;
            if (cameraSlot != 0) SetCamera(cameraSlot, 3);
        }
    }

    private void FinishCameraStop(int slot)
    {
        if (closingCameraSlot != slot) return;
        closingCameraSlot = 0;
        int next = pendingCameraSlot;
        pendingCameraSlot = 0;
        if (next != 0) StartCamera(next);
    }

    private void ClearFrame()
    {
        Volatile.Write(ref latestJpeg, null);
        connected = false;
    }

    protected override void SetVisibleCore(bool value)
    {
        base.SetVisibleCore(false);
    }

    private CameraPreview(IPAddress address, int port)
    {
        primaryAddress = address;
        CompanionPort = port;
        CameraAddon = new CameraAddonManager(AppDomain.CurrentDomain.BaseDirectory);
        MicAddon = new MicAddonManager(AppDomain.CurrentDomain.BaseDirectory, () => MicReturn == null || !MicReturn.IsBusyOrActive);
        MicReturn = new MicReturnSession(
            MicAddon,
            () => panel == null ? new string[0] : panel.ReadFollowReservedEndpoints(),
            slot => StopMicRequest(slot));
        listener = new TcpListener(IPAddress.Any, port);
        listener.Start();
        try { panel = new ControlPanel(this); }
        catch {
            MicReturn.Dispose();
            listener.Stop();
            throw;
        }

        var worker = new Thread(Receive) { IsBackground = true };
        worker.Start();
        Disposed += (sender, args) =>
        {
            if (MicReturn != null) MicReturn.Dispose();
            panel.Dispose();
            lock (controlLock)
            {
                disposed = true;
                pendingCameraSlot = 0;
                foreach (var session in sessions)
                    if (session != null) session.Client.Close();
            }
            listener.Stop();
            lock (cameraHostLock)
            {
                if (frameListener != null) frameListener.Stop();
                StopVirtualCamera();
            }
        };
    }

    [STAThread]
    private static int Main(string[] args)
    {
        WindowsEnvironment.EnablePerMonitorDpi();
        bool desktop = args.Length == 1 && args[0] == "--launch";
        if (desktop || args.Length == 1 && args[0] == "--open-devices")
        {
            EventWaitHandle runningPanel;
            if (EventWaitHandle.TryOpenExisting(OpenDevicesEvent, out runningPanel))
            {
                using (runningPanel) runningPanel.Set();
                return 0;
            }
            if (!desktop) return 1;
        }
        IPAddress address = IPAddress.Loopback;
        int port = desktop ? ControlPanel.ConfiguredCompanionPort(AppDomain.CurrentDomain.BaseDirectory) : 47996;
        if (!desktop && (args.Length != 2 || !IPAddress.TryParse(args[0], out address) ||
            !int.TryParse(args[1], out port) || port < 1 || port > 65535))
            return 2;

        Application.EnableVisualStyles();
        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
        try
        {
            bool ownsOpenEvent;
            using (var openDevices = new EventWaitHandle(false, EventResetMode.AutoReset, OpenDevicesEvent, out ownsOpenEvent))
            {
                if (!ownsOpenEvent && desktop)
                {
                    openDevices.Set();
                    return 0;
                }
                return RunPanel(address, port, desktop, openDevices);
            }
        }
        catch (Exception error)
        {
            MessageBox.Show(error.Message, "无法启动屏幕扩展控制台");
            return 1;
        }
    }

    private static int RunPanel(IPAddress address, int port, bool desktop, EventWaitHandle openDevices)
    {
        using (var window = new CameraPreview(address, port))
        {
            var application = new ApplicationContext();
            window.Disposed += (sender, e) => application.ExitThread();
            using (var ui = new WindowsFormsSynchronizationContext())
            {
                var openWait = ThreadPool.RegisterWaitForSingleObject(openDevices, (_, timedOut) =>
                {
                    if (window.IsDisposed) return;
                    try
                    {
                        ui.Post(ignored =>
                        {
                            if (window.IsDisposed) return;
                            if (window.StartupFailed) window.InitializeDesktop();
                            window.panel.Open("#devices");
                        }, null);
                    }
                    catch (InvalidOperationException)
                    {
                        // The message pump may finish between signaling and posting.
                    }
                }, null, Timeout.Infinite, false);
                try
                {
                    if (desktop)
                    {
                        window.InitializeDesktop();
                        window.panel.Open("#devices");
                    }
                    Application.Run(application);
                }
                finally
                {
                    using (var callbacksFinished = new ManualResetEvent(false))
                        if (openWait.Unregister(callbacksFinished)) callbacksFinished.WaitOne();
                }
            }
        }
        return 0;
    }

    private void InitializeDesktop()
    {
        startupMessage = "正在检查移动热点和 USB 网络…";
        startupState = 1;
        ThreadPool.QueueUserWorkItem(ignored => {
            try
            {
                string script = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "launch.ps1");
                var start = PowerShellProcess.StartInfo("try { & " + PowerShellProcess.Quote(script) +
                    " -Desktop -PanelReady; exit $LASTEXITCODE } catch { [Console]::Error.WriteLine($_.Exception.Message); exit 1 }");
                using (var launcher = new Process { StartInfo = start })
                {
                    launcher.OutputDataReceived += (sender, data) => {
                        if (data.Data == null) return;
                        if (data.Data.StartsWith("[2/3]", StringComparison.Ordinal))
                            startupMessage = "正在启动串流组件… 如果 Windows 询问管理员权限，请确认。";
                        else if (data.Data.StartsWith("[3/3]", StringComparison.Ordinal))
                            startupMessage = "正在准备控制台，连接时将自动检查虚拟副屏…";
                    };
                    launcher.Start();
                    launcher.BeginOutputReadLine();
                    launcher.BeginErrorReadLine();
                    launcher.WaitForExit();
                    if (launcher.ExitCode != 0) throw new InvalidOperationException();
                }
                startupMessage = null;
                startupState = 0;
            }
            catch (Exception error)
            {
                if (!(error is InvalidOperationException) && !(error is System.ComponentModel.Win32Exception)) throw;
                startupMessage = "启动失败。请确认管理员权限提示和网络连接，然后再次点击桌面上的屏幕扩展控制台。";
                startupState = 2;
            }
        });
    }

    private void Receive()
    {
        while (true)
        {
            TcpClient client;
            try { client = listener.AcceptTcpClient(); }
            catch (SocketException) { return; }
            catch (InvalidOperationException) { return; }

            var local = ((IPEndPoint)client.Client.LocalEndPoint).Address;
            bool usesUsbNetwork = NearbyDevices.IsUsbAddress(local);
            if (!primaryAddress.Equals(local) && !usesUsbNetwork &&
                !local.Equals(NearbyDevices.ActiveHotspotAddress()))
            {
                client.Close();
                continue;
            }

            if (Interlocked.Increment(ref receiveClients) <= 8)
                ThreadPool.QueueUserWorkItem(ignored => ReceiveClient(client, usesUsbNetwork));
            else
            {
                Interlocked.Decrement(ref receiveClients);
                client.Close();
            }
        }
    }

    private void ReceiveClient(TcpClient client, bool usesUsbNetwork)
    {
        int slot = 1;
        ControlSession session = null;
        bool delegatedToMic = false;
        try
        {
            try
            {
                client.ReceiveTimeout = 2000;
                using (var reader = new BinaryReader(client.GetStream(), Encoding.UTF8, true))
                {
                    int protocol = ReadNumber(reader);
                    if (protocol == MicReturnSession.Magic)
                    {
                        delegatedToMic = true;
                        if (MicReturn != null) MicReturn.HandleIncomingClient(client);
                        else client.Close();
                        return;
                    }
                    bool supportsMic = protocol == 0x54444339;
                    bool supportsSelectDisplay = supportsMic || protocol == 0x54444338;
                    bool supportsDisconnect = supportsSelectDisplay || protocol == 0x54444337;
                    bool supportsAudio = supportsDisconnect || protocol == 0x54444336;
                    bool supportsTrackpad = supportsAudio || protocol == 0x54444335;
                    bool supportsSettings = supportsTrackpad || protocol == 0x54444334;
                    bool remote = supportsSettings || protocol == 0x54444333;
                    if (!remote && protocol != 0x54444331 && protocol != 0x54444332) return;

                    var candidate = new ControlSession { Client = client, Remote = remote,
                        CanDisconnect = supportsDisconnect, CanSelectDisplay = supportsSelectDisplay,
                        CanMic = supportsMic, UsesUsbNetwork = usesUsbNetwork };
                    if (supportsAudio)
                    {
                        slot = reader.ReadByte();
                        Guid id;
                        if ((slot != 1 && slot != 2) ||
                            !Guid.TryParseExact(Encoding.ASCII.GetString(reader.ReadBytes(36)), "D", out id)) return;
                        candidate.Id = id.ToString("D");
                    }
                    if (remote || protocol == 0x54444332) candidate.Name = ReadDeviceName(reader);
                    if (remote) candidate.CanSwitch = reader.ReadBoolean();
                    if (supportsSettings)
                    {
                        candidate.Active = ReadMode(reader);
                        candidate.Saved = ReadMode(reader);
                    }
                    if (supportsTrackpad) candidate.Trackpad = reader.ReadBoolean();
                    if (supportsAudio)
                    {
                        candidate.Audio = reader.ReadBoolean();
                        candidate.SavedAudio = reader.ReadBoolean();
                    }
                    if (supportsDisconnect)
                        candidate.ReconnectTarget = NearbyDevices.FromControlSession(candidate.Id,
                            client.Client.LocalEndPoint as IPEndPoint, client.Client.RemoteEndPoint as IPEndPoint);
                    client.ReceiveTimeout = remote ? 10000 : 2000;
                    client.SendTimeout = 500;
                    lock (controlLock)
                    {
                        if (disposed || sessions[slot - 1] != null || !remote && (cameraSlot != 0 || closingCameraSlot != 0))
                            return;
                        sessions[slot - 1] = session = candidate;
                        if (supportsAudio) client.GetStream().WriteByte(0x7e);
                    }
                    while (true)
                    {
                        int length = ReadNumber(reader);
                        if (length == -2) continue;
                        if (length == -7 && supportsMic)
                        {
                            if (MicReturn != null) MicReturn.OnDeviceDenied(slot, session.Id);
                            continue;
                        }
                        if (length == -6 && supportsAudio)
                        {
                            bool enabled = reader.ReadBoolean();
                            lock (controlLock) session.SavedAudio = enabled;
                            continue;
                        }
                        if (length == -5 && supportsTrackpad)
                        {
                            bool trackpad = reader.ReadBoolean();
                            lock (controlLock) session.Trackpad = trackpad;
                            continue;
                        }
                        if (length == -4 && supportsSettings)
                        {
                            var saved = ReadMode(reader);
                            lock (controlLock) session.Saved = saved;
                            continue;
                        }
                        if (length == 0 || length == -1 || length == -3)
                        {
                            lock (controlLock)
                            {
                                session.Denied = length == -1;
                                if (cameraSlot == slot && length != 0) cameraSlot = 0;
                                if (cameraSlot == slot || !remote || closingCameraSlot == slot || length != 0 && cameraSlot == 0)
                                    ClearFrame();
                                if (length == 0 || length == -3) FinishCameraStop(slot);
                            }
                            continue;
                        }
                        if (length < 0 || length > 512 * 1024) break;
                        byte[] jpeg = reader.ReadBytes(length);
                        if (jpeg.Length != length) break;
                        if (!CameraAddon.Ready) continue;
                        using (var data = new MemoryStream(jpeg))
                        using (Image.FromStream(data, false, true))
                        {
                            lock (controlLock)
                            {
                                if (remote && cameraSlot != slot) continue;
                                Volatile.Write(ref latestJpeg, jpeg);
                                connected = true;
                                if (Volatile.Read(ref cameraHostRequested) == 0 && Interlocked.Exchange(ref cameraHostRequested, 1) == 0)
                                    ThreadPool.QueueUserWorkItem(_ => StartVirtualCamera());
                            }
                        }
                    }
                }
            }
            catch (IOException) { }
            catch (ArgumentException) { }
            catch (SocketException) { }
            finally
            {
                if (!delegatedToMic)
                {
                    try { client.Close(); }
                    catch (Exception) { }
                }
                bool disconnectedMicSlot = false;
                lock (controlLock)
                {
                    if (session != null)
                    {
                        sessions[slot - 1] = null;
                        disconnectedMicSlot = true;
                        if (pendingCameraSlot == slot) pendingCameraSlot = 0;
                        if (cameraSlot == slot || slot == 1 && !session.Remote)
                        {
                            if (cameraSlot == slot) cameraSlot = 0;
                            ClearFrame();
                        }
                        FinishCameraStop(slot);
                    }
                }
                if (disconnectedMicSlot && MicReturn != null)
                    MicReturn.OnDeviceDisconnected(slot);
                Interlocked.Decrement(ref receiveClients);
            }
        }
        finally { }
    }

    private void ServeLocalFrames(TcpListener frames)
    {
        while (true)
        {
            try
            {
                using (var client = frames.AcceptTcpClient())
                using (var writer = new BinaryWriter(client.GetStream()))
                {
                    client.SendTimeout = 250;
                    byte[] jpeg = Volatile.Read(ref latestJpeg);
                    writer.Write(jpeg == null ? 0 : jpeg.Length);
                    if (jpeg != null) writer.Write(jpeg);
                }
            }
            catch (IOException) { }
            catch (SocketException) { return; }
            catch (InvalidOperationException) { return; }
        }
    }

    private void StartVirtualCamera()
    {
        lock (cameraHostLock)
        {
            if (!disposed && CameraAddon.Ready) LaunchVirtualCamera();
        }
    }

    private void LaunchVirtualCamera()
    {
        var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, CameraAddonManager.HostPath);
        var start = new ProcessStartInfo(path, "\"屏幕扩展 摄像头\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new System.Text.UTF8Encoding(false),
            StandardErrorEncoding = new System.Text.UTF8Encoding(false)
        };
        var frames = new TcpListener(IPAddress.Loopback, CompanionPort + 1);
        try
        {
            frames.Start();
            cameraHost = Process.Start(start);
            cameraHost.BeginOutputReadLine();
            cameraHost.BeginErrorReadLine();
            frameListener = frames;
            new Thread(() => ServeLocalFrames(frames)) { IsBackground = true }.Start();
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            frames.Stop();
            Trace.TraceError("Camera host or frame listener start: {0}", error);
        }
    }

    private void StopVirtualCamera()
    {
        if (cameraHost == null) return;
        try
        {
            if (!cameraHost.HasExited)
            {
                cameraHost.StandardInput.Close();
                if (!cameraHost.WaitForExit(1500)) cameraHost.Kill();
            }
        }
        catch (IOException) { }
        finally
        {
            cameraHost.Dispose();
            cameraHost = null;
        }
    }

    private static string ReadDeviceName(BinaryReader reader)
    {
        int length = ReadNumber(reader);
        if (length < 1 || length > 512) throw new IOException("Invalid tablet name.");
        byte[] bytes = reader.ReadBytes(length);
        if (bytes.Length != length) throw new EndOfStreamException();
        string name = Encoding.UTF8.GetString(bytes);
        var clean = new StringBuilder();
        foreach (char letter in name)
        {
            if (!char.IsControl(letter) && letter != '"' && letter != '\\')
                clean.Append(letter);
            if (clean.Length == 48) break;
        }
        name = clean.ToString().Trim();
        return name.Length == 0 ? null : name;
    }


    private static int ReadNumber(BinaryReader reader)
    {
        return IPAddress.NetworkToHostOrder(reader.ReadInt32());
    }

    private static StreamMode ReadMode(BinaryReader reader)
    {
        return new StreamMode(ReadNumber(reader), ReadNumber(reader), ReadNumber(reader));
    }
}


