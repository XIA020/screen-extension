using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Security.Cryptography;
using System.Web.Script.Serialization;
using System.Windows.Forms;

internal sealed class AudioFollowDisplay
{
    public sealed class RouteRecord
    {
        public string Applied;
        public string[] Original;
        public uint RoutedPid;
        public long RoutedStart;
    }

    public sealed class Settings
    {
        public string FollowDevice;
        public bool FollowPrimary;
        public bool LiveSwitch;
        public int FollowSlot;
        public Dictionary<string, RouteRecord> Routes = new Dictionary<string, RouteRecord>();
        // v3 recovery fields
        public string Application { get; set; }
        public string Applied { get; set; }
        public string[] Original { get; set; }
        public uint RoutedPid { get; set; }
        public long RoutedStart { get; set; }
    }

    private readonly string path;
    private readonly Func<Dictionary<string, List<AppProcess>>> applications;
    private readonly Func<IAudioPolicy> openPolicy;
    private readonly Func<string> endpointProvider;
    private readonly Func<string> liveEndpointProvider;
    private Settings state = new Settings();
    private bool storageFailed;
    private bool cancellationPending;
    private bool recovering;
    private string routingStatus;

    internal AudioFollowDisplay() : this(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TabletDisplay", "audio-follow.json"),
        ReadApplications, () => new AudioPolicy(),
        () => IsSupportedWindows() && CaptureHostVerified.Value ? FindEndpoint() : null,
        () => IsSupportedWindows() ? FindEndpoint() : null)
    {
    }

    internal AudioFollowDisplay(string path, Func<Dictionary<string, List<AppProcess>>> applications,
        Func<IAudioPolicy> openPolicy, Func<string> endpointProvider, Func<string> liveEndpointProvider = null)
    {
        this.path = path;
        this.applications = applications;
        this.openPolicy = openPolicy;
        this.endpointProvider = endpointProvider;
        this.liveEndpointProvider = liveEndpointProvider ?? endpointProvider;
        try
        {
            if (!File.Exists(path)) return;
            state = new JavaScriptSerializer().Deserialize<Settings>(File.ReadAllText(path));
            state.Routes = new Dictionary<string, RouteRecord>(state.Routes, StringComparer.OrdinalIgnoreCase);
            if (state.Applied != null)
            {
                state.Routes.Add(state.Application, new RouteRecord {
                    Applied = state.Applied, Original = state.Original,
                    RoutedPid = state.RoutedPid, RoutedStart = state.RoutedStart
                });
                state.Applied = null;
            }
            if (state.Routes.Any(item => item.Value == null || item.Value.Original == null ||
                item.Value.Original.Length != 2 || string.IsNullOrEmpty(item.Value.Applied)))
                throw new InvalidDataException("Invalid audio recovery record");
            recovering = state.Routes.Count != 0;
        }
        catch
        {
            storageFailed = true;
            state = new Settings();
        }
    }

    internal static readonly string LiveHostPath = Path.Combine(
        AppDomain.CurrentDomain.BaseDirectory, "live-audio-host", "sunshine.exe");
    internal const string LiveHostSha256 = "3C36DF6214CB5A7C055A2BCC7AC954762DF4849DB8041357A026BF22B5BBA814";
    internal static readonly string LegacyHostPath = Path.Combine(
        AppDomain.CurrentDomain.BaseDirectory, "audio-capture-host", "sunshine.exe");
    internal const string LegacyHostSha256 = "A5A2B4458A3073D8CBE25962B29E85DCEE538B53A67CE887EC3B48B59797F9EF";

    internal static string HostPath
    {
        get { return File.Exists(LiveHostPath) ? LiveHostPath : LegacyHostPath; }
    }

    private static readonly Lazy<bool> CaptureHostVerified = new Lazy<bool>(HostAvailable);

    private static bool VerifyBinaryHash(string binaryPath, string expectedSha256)
    {
        try
        {
            if (!File.Exists(binaryPath)) return false;
            using (var file = File.OpenRead(binaryPath))
            using (var hash = SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(file)).Replace("-", "") == expectedSha256;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static bool HostAvailable()
    {
        return VerifyBinaryHash(LiveHostPath, LiveHostSha256) || VerifyBinaryHash(LegacyHostPath, LegacyHostSha256);
    }

    internal bool NeedsUpdate { get { return Enabled || cancellationPending || state.Routes.Count != 0; } }
    internal bool Enabled { get { return state.FollowDevice != null && !storageFailed; } }
    internal bool AppliesTo(string device) { return Enabled && Same(state.FollowDevice, device); }
    internal bool ReusesPrimary { get { return Enabled && state.FollowPrimary; } }
    internal bool IsLiveSwitch { get { return Enabled && state.LiveSwitch; } }
    internal int FollowSlot { get { return Enabled ? state.FollowSlot : 0; } }
    internal string FollowDeviceId { get { return state.FollowDevice; } }
    internal bool StorageFailed { get { return storageFailed; } }
    internal bool Recovering { get { return recovering; } }
    internal int ActiveRouteCount { get { return state.Routes.Count; } }
    internal string RoutingStatus { get { return routingStatus; } }
    internal string Endpoint { get { return Enabled ? (state.LiveSwitch ? AvailableLiveEndpoint() : AvailableEndpoint()) : null; } }

    internal string FollowEndpoint { get { return AvailableEndpoint(); } }
    internal string LiveFollowEndpoint { get { return AvailableLiveEndpoint(); } }

    internal string[] ReservedRenderEndpoints()
    {
        var reserved = new List<string>();
        foreach (string candidate in new[] { Endpoint, AvailableEndpoint(), AvailableLiveEndpoint() })
        {
            if (!string.IsNullOrWhiteSpace(candidate) &&
                !reserved.Any(existing => Same(existing, candidate)))
                reserved.Add(candidate);
        }
        return reserved.ToArray();
    }

    internal bool ConflictsWithMicEndpoint(string renderEndpointId, string deviceKey, IEnumerable<AudioDefaultEndpoints.Endpoint> activeEndpoints = null)
    {
        if (string.IsNullOrWhiteSpace(renderEndpointId)) return true;
        var reserved = ReservedRenderEndpoints();
        if (reserved.Any(id => Same(id, renderEndpointId))) return true;
        if (activeEndpoints != null)
        {
            foreach (var endpoint in activeEndpoints)
            {
                if (endpoint == null) continue;
                if (Same(endpoint.Id, renderEndpointId) &&
                    (AudioDefaultEndpoints.IsCable(endpoint) || AudioDefaultEndpoints.IsSteamSpeakers(endpoint)))
                    return true;
                if (!string.IsNullOrWhiteSpace(deviceKey) &&
                    reserved.Any(id => Same(id, endpoint.Id)) &&
                    Same(AudioDefaultEndpoints.DeviceIdentityKey(endpoint), deviceKey))
                    return true;
            }
        }
        return false;
    }

    private string AvailableEndpoint()
    {
        return storageFailed ? null : endpointProvider();
    }

    private string AvailableLiveEndpoint()
    {
        return storageFailed ? null : liveEndpointProvider();
    }

    internal object Describe(string bound, bool active)
    {
        bool available = AvailableEndpoint() != null;
        string status = storageFailed ? "声音跟随设置无法读取。" :
            !available ? "声音跟随需要 Windows 11 24H2 或更新版本，以及可用的专用音频通道。" :
            recovering ? "等待已路由的应用恢复原输出。" :
            !Enabled ? (state.Routes.Count != 0 ? "正在恢复应用原输出。" :
                bound == null ? null : "已恢复应用原输出。下次连接改用常规声音通道。") :
            active ? routingStatus : "等待设备连接到专用音频通道。";
        return new { followDevice = state.FollowDevice, available = available, captureBound = bound != null, status = status };
    }

    internal void Configure(string device, bool enabled, bool usePrimary = false)
    {
        if (storageFailed) throw new InvalidOperationException("声音跟随设置无法读取。");
        if (enabled && AvailableEndpoint() == null)
            throw new InvalidOperationException("专用音频通道未就绪。");
        if (!enabled && !AppliesTo(device)) return;
        string previous = state.FollowDevice;
        bool previousPrimary = state.FollowPrimary;
        bool previousLive = state.LiveSwitch;
        int previousSlot = state.FollowSlot;
        state.FollowDevice = enabled ? device : null;
        state.FollowPrimary = enabled && (usePrimary || Same(previous, device) && previousPrimary);
        state.LiveSwitch = false;
        state.FollowSlot = enabled ? 2 : 0;
        try { Save(); }
        catch
        {
            state.FollowDevice = previous;
            state.FollowPrimary = previousPrimary;
            state.LiveSwitch = previousLive;
            state.FollowSlot = previousSlot;
            throw;
        }
        if (!enabled) Restore();
    }

    internal void ConfigureLive(string device, int slot, bool enabled)
    {
        if (storageFailed) throw new InvalidOperationException("声音跟随设置无法读取。");
        if (enabled && (slot != 1 && slot != 2 || AvailableLiveEndpoint() == null))
            throw new InvalidOperationException("专用虚拟音频端点未就绪。");
        if (!enabled && !AppliesTo(device)) return;
        string previous = state.FollowDevice;
        bool previousPrimary = state.FollowPrimary;
        bool previousLive = state.LiveSwitch;
        int previousSlot = state.FollowSlot;
        state.FollowDevice = enabled ? device : null;
        state.FollowPrimary = false;
        state.LiveSwitch = enabled;
        state.FollowSlot = enabled ? slot : 0;
        try { Save(); }
        catch
        {
            state.FollowDevice = previous;
            state.FollowPrimary = previousPrimary;
            state.LiveSwitch = previousLive;
            state.FollowSlot = previousSlot;
            throw;
        }
        if (!enabled) Restore();
    }

    internal void CancelFollow(string device)
    {
        if (!AppliesTo(device)) return;
        state.FollowDevice = null;
        state.FollowPrimary = false;
        state.LiveSwitch = false;
        state.FollowSlot = 0;
        cancellationPending = true;
        try { Save(); }
        finally { Restore(); }
    }

    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        string pending = path + ".pending";
        byte[] contents = System.Text.Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(state));
        using (var file = new FileStream(pending, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            file.Write(contents, 0, contents.Length);
            file.Flush(true);
        }
        if (File.Exists(path)) File.Replace(pending, path, null);
        else File.Move(pending, path);
        cancellationPending = false;
    }

    private static bool Same(string left, string right)
    {
        return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }

    internal void Update(string display, string bound, bool active)
    {
        if (cancellationPending)
        {
            try { Save(); }
            catch (IOException error) { Trace.TraceWarning(error.Message); }
            catch (UnauthorizedAccessException error) { Trace.TraceWarning(error.Message); }
        }
        if (recovering || !Enabled || !active || display == null || bound == null || !Same(bound, Endpoint))
        {
            Restore();
            return;
        }
        if (!EndpointReady(bound))
        {
            InvalidateEndpointCache();
            Restore();
            return;
        }
        Route(display, bound);
    }

    internal void Restore()
    {
        if (state.Routes.Count != 0) Route(null, null);
        if (state.Routes.Count == 0) recovering = false;
    }

    private void Route(string display, string endpoint)
    {
        try
        {
            var currentApplications = applications();
            using (var policy = openPolicy())
            {
                foreach (var pair in currentApplications)
                {
                    var windows = pair.Value.SelectMany(item => item.Screens).ToArray();
                    bool route = display != null && windows.Length > 0 && windows.All(screen => Same(screen, display)) &&
                        pair.Value.All(item => item.Screens.Count != 0);
                    RouteRecord record;
                    state.Routes.TryGetValue(pair.Key, out record);
                    if (!route && record == null) continue;
                    var process = pair.Value.FirstOrDefault(item => record != null && item.Id == record.RoutedPid &&
                        item.Started.Ticks == record.RoutedStart) ?? pair.Value[0];
                    string[] current;
                    if (!process.IsCurrent()) continue;
                    try { current = Enumerable.Range(0, 2).Select(role => policy.Read(process.Id, role)).ToArray(); }
                    catch (COMException) { continue; }
                    if (record == null)
                    {
                        record = new RouteRecord {
                            Applied = @"\\?\SWD#MMDEVAPI#" + endpoint + "#{e6327cad-dcec-4949-ae8a-991e976a79d2}",
                            Original = current, RoutedPid = process.Id, RoutedStart = process.Started.Ticks
                        };
                        state.Routes.Add(pair.Key, record);
                        try { Save(); }
                        catch { state.Routes.Remove(pair.Key); throw; }
                    }
                    bool complete = true;
                    for (int role = 0; role < current.Length; role++)
                    {
                        string from = route ? record.Original[role] : record.Applied;
                        string to = route ? record.Applied : record.Original[role];
                        if (Same(current[role], from) && !Same(current[role], to))
                        {
                            try
                            {
                                complete &= process.IsCurrent() && policy.Write(process.Id, role, to) >= 0 &&
                                    Same(policy.Read(process.Id, role), to);
                            }
                            catch (COMException) { complete = false; }
                        }
                    }
                    if (!route && complete)
                    {
                        state.Routes.Remove(pair.Key);
                        try { Save(); }
                        catch { state.Routes.Add(pair.Key, record); throw; }
                    }
                }
            }
            routingStatus = "正在按应用窗口所在屏幕切换声音。";
        }
        catch (Exception error)
        {
            routingStatus = "声音路由暂不可用，已保留恢复记录。";
            Trace.TraceWarning(error.ToString());
        }
    }

    internal sealed class AppProcess
    {
        internal uint Id;
        internal DateTime Started;
        internal string Path;
        internal Func<bool> IsCurrent;
        internal readonly List<string> Screens = new List<string>();
    }

    private static Dictionary<string, List<AppProcess>> ReadApplications()
    {
        DateTime windowSnapshotStarted = DateTime.UtcNow;
        var screens = new Dictionary<uint, List<string>>();
        var layout = Screen.AllScreens.Select(screen => new KeyValuePair<string, Rectangle>(screen.DeviceName, screen.Bounds)).ToArray();
        EnumWindows((window, ignored) =>
        {
            if (!IsWindowVisible(window) || IsIconic(window) || GetWindowTextLength(window) == 0)
                return true;
            uint id;
            GetWindowThreadProcessId(window, out id);
            List<string> found;
            if (!screens.TryGetValue(id, out found))
                screens.Add(id, found = new List<string>());
            string display = ScreenArrangement.PhysicalWindowDisplay(window, layout);
            if (display != null) found.Add(display);
            return true;
        }, IntPtr.Zero);

        uint session;
        using (var current = Process.GetCurrentProcess()) session = (uint)current.SessionId;
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "CameraPreview", "explorer", "ShellExperienceHost", "StartMenuExperienceHost",
            "SearchHost", "TextInputHost", "ApplicationFrameHost", "sunshine", "dwm"
        };
        // Keep windowless processes in the same session for inheritance, same-image
        // routing conflicts and restoration after an app closes its last window.
        var matches = new Dictionary<uint, AppProcess>();
        var image = new System.Text.StringBuilder(32768);
        var parents = ReadParents(entry =>
        {
            uint processSession;
            if (excluded.Contains(Path.GetFileNameWithoutExtension(entry.Executable)) ||
                !ProcessIdToSessionId(entry.Id, out processSession) || processSession != session)
                return;
            image.Clear();
            DateTime started;
            if (!ReadProcessIdentity(entry.Id, image, out started)) return;
            var item = new AppProcess { Id = entry.Id, Started = started, Path = image.ToString() };
            item.IsCurrent = () => IsCurrent(item);
            List<string> found;
            if (started.ToUniversalTime() <= windowSnapshotStarted && screens.TryGetValue(item.Id, out found))
                item.Screens.AddRange(found);
            matches.Add(item.Id, item);
        });
        InheritWindowScreens(matches, parents);
        return matches.Values.GroupBy(process => process.Path, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.OrderBy(process => process.Started).ToList(),
                StringComparer.OrdinalIgnoreCase);
    }

    internal static void InheritWindowScreens(Dictionary<uint, AppProcess> matches, Dictionary<uint, uint> parents)
    {
        var windowsByProcess = matches.Values.Where(item => item.Screens.Count != 0)
            .ToDictionary(item => item.Id, item => item.Screens.ToArray());
        foreach (var item in matches.Values.Where(item => item.Screens.Count == 0))
        {
            var child = item;
            var visited = new HashSet<uint> { item.Id };
            uint parent;
            AppProcess ancestor;
            while (parents.TryGetValue(child.Id, out parent) && matches.TryGetValue(parent, out ancestor) &&
                ancestor.Started <= child.Started && visited.Add(parent))
            {
                string[] screens;
                if (windowsByProcess.TryGetValue(ancestor.Id, out screens))
                {
                    item.Screens.AddRange(screens);
                    break;
                }
                child = ancestor;
            }
        }
    }

    private static bool IsCurrent(AppProcess item)
    {
        DateTime started;
        // Creation time and PID identify the same process whose executable path was read.
        return ReadProcessIdentity(item.Id, null, out started) && started == item.Started;
    }

    private static bool ReadProcessIdentity(uint id, System.Text.StringBuilder image, out DateTime started)
    {
        started = default(DateTime);
        IntPtr process = OpenProcess(0x1000, false, id);
        if (process == IntPtr.Zero) return false;
        try
        {
            long created, exited, kernel, user;
            if (!GetProcessTimes(process, out created, out exited, out kernel, out user) || exited != 0)
                return false;
            if (image != null)
            {
                int length = image.Capacity;
                if (!QueryFullProcessImageName(process, 0, image, ref length)) return false;
            }
            started = DateTime.FromFileTime(created);
            return true;
        }
        finally { CloseHandle(process); }
    }

    [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint id);
    [DllImport("kernel32.dll")] private static extern bool GetProcessTimes(IntPtr process,
        out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll")] private static extern bool ProcessIdToSessionId(uint id, out uint session);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(IntPtr process, int flags,
        System.Text.StringBuilder image, ref int length);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, Usage, Id;
        public UIntPtr Heap;
        public uint Module, Threads, Parent, Priority, Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Executable;
    }

    private static Dictionary<uint, uint> ReadParents(Action<ProcessEntry> readProcess)
    {
        var parents = new Dictionary<uint, uint>();
        var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot == new IntPtr(-1)) return parents;
        try
        {
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf(typeof(ProcessEntry)) };
            if (Process32First(snapshot, ref entry))
                do
                {
                    parents[entry.Id] = entry.Parent;
                    readProcess(entry);
                } while (Process32Next(snapshot, ref entry));
            return parents;
        }
        finally { CloseHandle(snapshot); }
    }

    [DllImport("kernel32.dll")] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint process);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);

    private delegate bool WindowCallback(IntPtr window, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, IntPtr data);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint id);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(IntPtr window);

    internal static bool CaptureReady(string log, string endpoint)
    {
        int sink = log.LastIndexOf("Capturing audio from sink [", StringComparison.Ordinal);
        int opus = log.LastIndexOf("Opus initialized:", StringComparison.Ordinal);
        int failed = new[] { "Couldn't resolve audio sink", "Unable to initialize audio capture", "There will be no audio" }
            .Max(message => log.LastIndexOf(message, StringComparison.Ordinal));
        int disconnected = log.LastIndexOf("CLIENT DISCONNECTED", StringComparison.Ordinal);
        int clients = Regex.Matches(log, @"(?m)^.*Info: CLIENT CONNECTED\r?$").Count -
            Regex.Matches(log, @"(?m)^.*Info: CLIENT DISCONNECTED\r?$").Count;
        return clients == 1 && sink >= 0 && opus > sink && opus > failed && opus > disconnected &&
            log.IndexOf("Capturing audio from sink [" + endpoint + "]", sink, StringComparison.OrdinalIgnoreCase) == sink;
    }

    private static bool IsSupportedWindows()
    {
        return WindowsEnvironment.SupportsAudioFollow(WindowsEnvironment.NativeArchitecture(), WindowsEnvironment.Build());
    }

    internal static bool ValidEndpoint(string endpoint)
    {
        Guid id;
        return endpoint != null && Regex.IsMatch(endpoint,
            @"^\{0\.0\.0\.00000000\}\.\{[0-9a-fA-F-]{36}\}$") &&
            Guid.TryParse(endpoint.Substring(endpoint.LastIndexOf('{')), out id);
    }

    private static readonly object EndpointCacheLock = new object();
    private static readonly System.Diagnostics.Stopwatch EndpointCacheClock = System.Diagnostics.Stopwatch.StartNew();
    private static long endpointCacheUntil;
    private static string cachedEndpoint;

    internal static void InvalidateEndpointCache()
    {
        lock (EndpointCacheLock) endpointCacheUntil = 0;
    }

    internal static bool HasCableEndpoint() { return FindEndpoint() != null; }

    private static string FindEndpoint()
    {
        lock (EndpointCacheLock)
        {
            if (EndpointCacheClock.ElapsedMilliseconds < endpointCacheUntil) return cachedEndpoint;
            try
            {
                cachedEndpoint = AudioDefaultEndpoints.RoutingCandidates(AudioDefaultEndpoints.ActiveEndpoints())
                    .Select(endpoint => endpoint.Id).FirstOrDefault(EndpointReady);
                endpointCacheUntil = EndpointCacheClock.ElapsedMilliseconds + 1000;
                return cachedEndpoint;
            }
            catch (COMException) { return null; }
        }
    }

    internal static bool EndpointReady(string endpoint)
    {
        if (!ValidEndpoint(endpoint)) return false;
        IDeviceEnumerator devices = null;
        IDevice device = null;
        try
        {
            devices = (IDeviceEnumerator)new DeviceEnumerator();
            devices.GetDevice(endpoint, out device);
            uint status;
            device.GetState(out status);
            if (status != 1) return false;
            for (int role = 0; role < 3; role++)
            {
                IDevice current;
                devices.GetDefaultAudioEndpoint(0, role, out current);
                try
                {
                    string id;
                    current.GetId(out id);
                    if (Same(id, endpoint)) return false;
                }
                finally { Marshal.ReleaseComObject(current); }
            }
            return true;
        }
        catch (COMException) { return false; }
        finally
        {
            if (device != null) Marshal.ReleaseComObject(device);
            if (devices != null) Marshal.ReleaseComObject(devices);
        }
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class DeviceEnumerator { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeviceEnumerator
    {
        void EnumAudioEndpoints(int flow, uint mask, out IntPtr collection);
        void GetDefaultAudioEndpoint(int flow, int role, out IDevice device);
        void GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDevice
    {
        void Activate(ref Guid iid, uint context, IntPtr parameters, out IntPtr instance);
        void OpenPropertyStore(uint access, out IntPtr store);
        void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        void GetState(out uint state);
    }

    internal interface IAudioPolicy : IDisposable
    {
        string Read(uint pid, int role);
        int Write(uint pid, int role, string endpoint);
    }

    private sealed class AudioPolicy : IAudioPolicy
    {
        private IntPtr factory;
        private readonly bool uninitialize;
        private readonly ReadEndpoint read;
        private readonly WriteEndpoint write;

        [DllImport("api-ms-win-core-winrt-l1-1-0.dll")] private static extern int RoInitialize(uint kind);
        [DllImport("api-ms-win-core-winrt-l1-1-0.dll")] private static extern void RoUninitialize();
        [DllImport("api-ms-win-core-winrt-l1-1-0.dll")] private static extern int RoGetActivationFactory(IntPtr name, ref Guid iid, out IntPtr factory);
        [DllImport("api-ms-win-core-winrt-string-l1-1-0.dll")] private static extern int WindowsCreateString(
            [MarshalAs(UnmanagedType.LPWStr)] string value, int length, out IntPtr result);
        [DllImport("api-ms-win-core-winrt-string-l1-1-0.dll")] private static extern int WindowsDeleteString(IntPtr value);
        [DllImport("api-ms-win-core-winrt-string-l1-1-0.dll")] private static extern IntPtr WindowsGetStringRawBuffer(IntPtr value, out uint length);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ReadEndpoint(IntPtr instance, uint pid, int flow, int role, out IntPtr endpoint);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int WriteEndpoint(IntPtr instance, uint pid, int flow, int role, IntPtr endpoint);

        internal AudioPolicy()
        {
            int hr = RoInitialize(1);
            uninitialize = hr >= 0;
            if (hr != unchecked((int)0x80010106)) Marshal.ThrowExceptionForHR(hr);
            try
            {
                const string className = "Windows.Media.Internal.AudioPolicyConfig";
                IntPtr name;
                Marshal.ThrowExceptionForHR(WindowsCreateString(className, className.Length, out name));
                try
                {
                    var iid = new Guid("ab3d4648-e242-459f-b02f-541c70306324");
                    Marshal.ThrowExceptionForHR(RoGetActivationFactory(name, ref iid, out factory));
                }
                finally { WindowsDeleteString(name); }
                var table = Marshal.ReadIntPtr(factory);
                read = (ReadEndpoint)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(table, 26 * IntPtr.Size), typeof(ReadEndpoint));
                write = (WriteEndpoint)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(table, 25 * IntPtr.Size), typeof(WriteEndpoint));
            }
            catch { Dispose(); throw; }
        }

        public string Read(uint pid, int role)
        {
            IntPtr value;
            int hr = read(factory, pid, 0, role, out value);
            try
            {
                if (hr == unchecked((int)0x80070490)) return null;
                if (hr < 0) throw new COMException("Cannot read application route（无法读取应用原输出）", hr);
                if (value == IntPtr.Zero) return null;
                uint length;
                var buffer = WindowsGetStringRawBuffer(value, out length);
                return length == 0 ? null : Marshal.PtrToStringUni(buffer, (int)length);
            }
            finally { if (value != IntPtr.Zero) WindowsDeleteString(value); }
        }

        public int Write(uint pid, int role, string endpoint)
        {
            IntPtr value = IntPtr.Zero;
            if (endpoint != null) Marshal.ThrowExceptionForHR(WindowsCreateString(endpoint, endpoint.Length, out value));
            try { return write(factory, pid, 0, role, value); }
            finally { if (value != IntPtr.Zero) WindowsDeleteString(value); }
        }

        public void Dispose()
        {
            if (factory != IntPtr.Zero) Marshal.Release(factory);
            if (uninitialize) RoUninitialize();
        }
    }
}
