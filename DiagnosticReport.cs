using System;
using System.Collections.Generic;
using System.Globalization;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Management;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using TabletDisplay;

internal static class DiagnosticReport
{
    private static readonly int[] Ports = { 47984, 47989, 48010, 49984, 49989, 50010, 47996, 47998 };
    private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);
    private const int LogLimit = 256 * 1024;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetSystemDefaultLocaleName(StringBuilder locale, int count);
    [DllImport("kernel32.dll")] private static extern uint GetACP();
    [DllImport("kernel32.dll")] private static extern uint GetOEMCP();
    [DllImport("kernel32.dll")] private static extern uint GetConsoleCP();
    [DllImport("kernel32.dll")] private static extern uint GetConsoleOutputCP();

    internal static object Collect(string primaryLog, string secondaryDirectory, bool audioFollowAvailable, string isolation = "legacy", int primaryPort = 47989, int secondaryPort = 49989,
        Func<DisplayPaths.DesktopLayout, object[]> capture = null, Func<object> audioState = null,
        Func<DisplayPaths.DesktopLayout, object> orphanState = null, Func<object> micState = null)
    {
        string root = AppDomain.CurrentDomain.BaseDirectory;
        string data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TabletDisplay");
        var locale = new StringBuilder(85);
        GetSystemDefaultLocaleName(locale, locale.Capacity);
        return new
        {
            schemaVersion = 1,
            version = AppVersion.Number,
            releaseTag = AppVersion.Tag,
            channel = AppVersion.Channel,
            windows = new { version = WindowsEnvironment.Build() >= 22000 ? "Windows 11" :
                WindowsEnvironment.Build() >= 10240 ? "Windows 10" : "unknown" },
            virtualDriver = Safe(ReadVirtualDriver, "unknown"),
            build = ReadBuild(root),
            osBuild = WindowsEnvironment.Build(),
            nativeArchitecture = WindowsEnvironment.NativeArchitecture(),
            supportLevel = WindowsEnvironment.SupportLevel(WindowsEnvironment.NativeArchitecture(), WindowsEnvironment.Build(),
                isolation == "dedicated" || isolation == "coexist"),
            hostIsolation = isolation == "dedicated" || isolation == "coexist" ? isolation : "legacy",
            streamingPorts = new { primaryPort, secondaryPort },
            region = locale.ToString(),
            windowsUiCulture = CultureInfo.InstalledUICulture.Name,
            userCulture = CultureInfo.CurrentCulture.Name,
            codePages = new { ansi = GetACP(), oem = GetOEMCP(), consoleInput = GetConsoleCP(), consoleOutput = GetConsoleOutputCP() },
            gpuAdapters = Safe(ReadGpuAdapters, new object[0]),
            display = Safe(() => ReadDisplays(capture, orphanState), null),
            sunshineServices = Safe(ReadServices, new object[0]),
            ports = Safe(() => ReadPorts(primaryPort, secondaryPort), new object[0]),
            audio = new { vbCableAvailable = Safe(AudioFollowDisplay.HasCableEndpoint, false), audioFollowAvailable, follow = audioState == null ? null : Safe(audioState, null) },
            micAddon = micState == null ? null : Safe(micState, null),
            textEncoding = "UTF-8",
            logs = new[] {
                ReadLog("primary-sunshine", primaryLog),
                ReadLog("product-service", string.IsNullOrWhiteSpace(primaryLog) ? null :
                    Path.Combine(Path.GetDirectoryName(primaryLog) ?? "", "service.log")),
                ReadLog("sunshine-msi", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    "TabletDisplay", "sunshine-install.log")),
                ReadLog("secondary-sunshine", Path.Combine(secondaryDirectory, "sunshine.log")),
                ReadLog("audio-capture", Path.Combine(secondaryDirectory, "audio-capture", "sunshine.log")),
                ReadLog("reconnect", Path.Combine(data, "reconnect.log"))
            }
        };
    }

    private static T Safe<T>(Func<T> read, T fallback)
    {
        try { return read(); }
        catch (Exception) { return fallback; }
    }

    private static object ReadBuild(string root)
    {
        string[] values = Safe(() => File.ReadAllLines(Path.Combine(root, "build-info.txt"), StrictUtf8), new string[0]);
        DateTimeOffset timestamp;
        return new
        {
            commit = values.Length == 2 && Regex.IsMatch(values[0], @"\A[0-9a-f]{12}(?:-dirty)?\z") ? values[0] : "unknown",
            packagedAtUtc = values.Length == 2 && DateTimeOffset.TryParseExact(values[1], "o", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out timestamp) ? timestamp.UtcDateTime.ToString("o") : null
        };
    }

    private static string ReadVirtualDriver()
    {
        using (var query = new ManagementObjectSearcher(
            "SELECT HardwareID, ConfigManagerErrorCode FROM Win32_PnPEntity WHERE PNPClass='Display'"))
        using (var rows = query.Get())
        {
            string status = "missing";
            foreach (ManagementObject row in rows)
            {
                using (row)
                {
                    var hardware = row["HardwareID"] as string[];
                    if (hardware == null || !hardware.Contains(@"Root\MttVDD", StringComparer.OrdinalIgnoreCase)) continue;
                    if (row["ConfigManagerErrorCode"] != null && Convert.ToUInt32(row["ConfigManagerErrorCode"]) == 0)
                        return "installed";
                    status = "device-error";
                }
            }
            return status;
        }
    }

    private static object[] ReadGpuAdapters()
    {
        using (var query = new ManagementObjectSearcher("SELECT PNPDeviceID FROM Win32_VideoController"))
        using (var rows = query.Get())
        {
            return rows.Cast<ManagementObject>().Select(row => {
                using (row)
                {
                    Match match = Regex.Match(Convert.ToString(row["PNPDeviceID"]),
                        @"\APCI\\VEN_([0-9A-F]{4})&DEV_([0-9A-F]{4})(?:&|\\|$)", RegexOptions.IgnoreCase);
                    string vendor = match.Groups[1].Value.ToUpperInvariant();
                    string name = vendor == "10DE" ? "NVIDIA" : vendor == "1002" ? "AMD" :
                        vendor == "8086" ? "Intel" : vendor == "1414" ? "Microsoft" : "其他";
                    return (object)new { vendor = name, vendorId = vendor, deviceId = match.Groups[2].Value.ToUpperInvariant() };
                }
            }).ToArray();
        }
    }

    internal static object DescribeOrphanedDisplays(DisplayPaths.DesktopLayout layout, bool occupied,
        string retainedTarget, bool protectedNow)
    {
        return new {
            count = DisplayPaths.FindOrphanedTargets(layout, occupied, retainedTarget).Length,
            cleanupEligible = occupied || protectedNow ? 0 :
                DisplayPaths.RemovableOrphanedTargets(layout, false, retainedTarget).Length,
            state = occupied ? "stream-protected" : protectedNow ? "settling" : "idle"
        };
    }

    private static object ReadDisplays(Func<DisplayPaths.DesktopLayout, object[]> capture,
        Func<DisplayPaths.DesktopLayout, object> orphanState)
    {
        var layout = DisplayPaths.ReadDesktopLayout();
        return new
        {
            mttAvailable = DisplayPaths.AvailableMttCount(),
            otherVirtualAvailable = DisplayPaths.AvailableVirtualCount(false),
            topologyGeneration = layout.Generation,
            targets = DescribeTargets(layout.Targets),
            orphaned = Safe(() => orphanState == null ? null : orphanState(layout), null),
            capture = capture == null ? new object[0] : Safe(() => capture(layout), new object[0]),
            paths = layout.Sources.Select((source, index) => {
                string model = DisplayPaths.AdapterPciModel(source.AdapterLuid);
                return new {
                path = "DISPLAY-" + (index + 1),
                adapterLuid = source.AdapterLuid.ToString("X16", CultureInfo.InvariantCulture),
                adapterPciModel = model,
                adapterName = AdapterVendor(model),
                source.Width, source.Height, source.X, source.Y, source.Primary,
                virtualDisplay = layout.Targets.Any(target => target.SourceName == source.Name &&
                    (target.Mtt || target.OtherVirtual))
                };
            }).ToArray()
        };
    }

    internal static object[] DescribeTargets(IEnumerable<DisplayPaths.DesktopTarget> targets)
    {
        var cloneGroups = targets.Where(target => target.CloneGroup != null).Select(target => target.CloneGroup)
            .Distinct().ToList();
        return targets.Select((target, index) => (object)new {
            device = "TARGET-" + (index + 1),
            adapterLuid = target.AdapterLuid.ToString("X16", CultureInfo.InvariantCulture),
            targetId = target.TargetId,
            gdiSource = SafeGdiSource(target.SourceName),
            cloneGroup = target.CloneGroup == null ? (int?)null : cloneGroups.IndexOf(target.CloneGroup) + 1,
            width = target.Width, height = target.Height, refreshHz = target.RefreshHz, hdrEnabled = target.HdrEnabled,
            virtualDisplay = target.Mtt || target.OtherVirtual
        }).ToArray();
    }

    private static string SafeGdiSource(string name)
    {
        return Regex.IsMatch(name ?? "", @"\A\\\\\.\\DISPLAY[0-9]+\z", RegexOptions.IgnoreCase) ? name : null;
    }

    internal static object DescribeCapture(int slot, DisplayPaths.DesktopLayout layout, Rectangle bounds,
        string backend, int rebuilds, DisplayPaths.DesktopTarget expected, string binding, int requests, long? hostGeneration)
    {
        var sources = layout.Sources.Where(source => !bounds.IsEmpty &&
            bounds == new Rectangle(source.X, source.Y, source.Width, source.Height)).Take(2).ToArray();
        string actual = sources.Length == 1 ? sources[0].Name : null;
        return new {
            slot, backend, outputSource = SafeGdiSource(actual),
            outputTargets = layout.Targets.Where(target => actual != null && target.SourceName == actual)
                .Select(target => target.Key).ToArray(),
            expectedTarget = expected == null ? null : expected.Key,
            binding, rebuilds, rebuildRequests = requests, hostGeneration
        };
    }

    internal static long? HostGeneration(string executable, int slot, int? secondaryId, long secondaryStart)
    {
        if (slot == 2 && !secondaryId.HasValue) return null;
        long? generation = null;
        bool ambiguous = false;
        foreach (var process in Process.GetProcessesByName("sunshine"))
        {
            using (process)
            {
                try
                {
                    if (!string.Equals(process.MainModule.FileName, executable, StringComparison.OrdinalIgnoreCase)) continue;
                    long started = process.StartTime.ToUniversalTime().Ticks;
                    bool secondary = process.Id == secondaryId && (secondaryStart == 0 || started == secondaryStart);
                    if (secondary != (slot == 2)) continue;
                    if (generation.HasValue) ambiguous = true;
                    generation = started;
                }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            }
        }
        return ambiguous ? null : generation;
    }

    internal sealed class CaptureObservation
    {
        internal Rectangle Bounds;
        internal string Backend;
        internal int Rebuilds;
    }

    internal static CaptureObservation ParseCapture(string text)
    {
        var result = new CaptureObservation();
        var captures = Regex.Matches(text,
            @"Capture size\s*:\s*(\d+)x(\d+)\s+Offset\s*:\s*(-?\d+)x(-?\d+)");
        int initialized = 0;
        for (int i = 0; i < captures.Count; i++)
        {
            var capture = captures[i];
            int end = i + 1 == captures.Count ? text.Length : captures[i + 1].Index;
            string following = text.Substring(capture.Index + capture.Length, end - capture.Index - capture.Length);
            bool duplication = following.Contains("Desktop resolution [");
            bool frame = following.Contains("Capture format [");
            if (!duplication && !frame && i + 1 != captures.Count) continue;
            var values = capture.Groups;
            int x, y, width, height;
            if (int.TryParse(values[3].Value, out x) && int.TryParse(values[4].Value, out y) &&
                int.TryParse(values[1].Value, out width) && int.TryParse(values[2].Value, out height))
            {
                result.Bounds = new Rectangle(x, y, width, height);
                result.Backend = duplication ? "DXGI" : frame ? "WGC" : null;
                if (duplication || frame) initialized++;
            }
        }
        result.Rebuilds = Math.Max(0, initialized - 1);
        return result;
    }

    private static string AdapterVendor(string model)
    {
        if (model == null) return "未知适配器";
        switch (model.Split(':')[0])
        {
            case "10DE": return "NVIDIA";
            case "1002": return "AMD";
            case "8086": return "Intel";
            case "1414": return "Microsoft";
            default: return "其他适配器";
        }
    }

    private static object[] ReadServices()
    {
        using (var query = new ManagementObjectSearcher("SELECT Name, State FROM Win32_Service WHERE Name='SunshineService' OR Name='SunshineSvc' OR Name='TabletDisplayHostService'"))
        using (var rows = query.Get())
        {
            return rows.Cast<ManagementObject>().Select(row => {
                using (row)
                {
                    string state = Convert.ToString(row["State"]);
                    return (object)new {
                        name = new[] { "TabletDisplayHostService", "SunshineSvc", "SunshineService" }
                            .FirstOrDefault(candidate => string.Equals(candidate, Convert.ToString(row["Name"]), StringComparison.OrdinalIgnoreCase)) ?? "Unknown",
                        state = new[] { "Stopped", "Start Pending", "Stop Pending", "Running", "Continue Pending", "Pause Pending", "Paused" }
                            .Contains(state) ? state : "Unknown"
                    };
                }
            }).ToArray();
        }
    }

    private static object[] ReadPorts(int primaryPort, int secondaryPort)
    {
        var network = IPGlobalProperties.GetIPGlobalProperties();
        var tcp = new HashSet<int>(network.GetActiveTcpListeners().Select(item => item.Port));
        var udp = new HashSet<int>(network.GetActiveUdpListeners().Select(item => item.Port));
        var observed = Ports.Concat(new[] { primaryPort, secondaryPort }
            .Where(port => port > 5 && port < 65514).SelectMany(port =>
                new[] { -5, 0, 1, 9, 10, 11, 13, 21 }.Select(offset => port + offset))).Distinct();
        return observed.Select(port => (object)new { port, tcp = tcp.Contains(port), udp = udp.Contains(port) }).ToArray();
    }

    // Log messages may contain arbitrary secrets. Export only fixed event codes matched
    // against recent lines. Keep timestamps when parsed, never export message substrings.
    internal static object ReadLog(string source, string path)
    {
        var events = new Queue<object>();
        var eventCounts = new Dictionary<string, int>();
        string encoding = "unavailable";
        try
        {
            if (File.Exists(path))
            {
                using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var prefix = new byte[3];
                    int prefixLength = file.Read(prefix, 0, prefix.Length);
                    int bom = prefixLength >= 3 && prefix[0] == 239 && prefix[1] == 187 && prefix[2] == 191 ? 3 : 0;
                    Encoding decoder = StrictUtf8;
                    if (prefixLength >= 2 && ((prefix[0] == 255 && prefix[1] == 254) || (prefix[0] == 254 && prefix[1] == 255)))
                    {
                        bom = 2;
                        decoder = new UnicodeEncoding(prefix[0] == 254, true, true);
                    }
                    long offset = Math.Max(bom, file.Length - LogLimit);
                    if (bom == 2) offset += offset % 2;
                    file.Position = offset;
                    var bytes = new byte[LogLimit];
                    int length = 0, count;
                    while (length < bytes.Length && (count = file.Read(bytes, length, bytes.Length - length)) > 0) length += count;
                    int start = 0;
                    if (offset > bom && bom != 2)
                        while (start < length && (bytes[start] & 0xc0) == 0x80) start++;
                    string text;
                    try
                    {
                        text = decoder.GetString(bytes, start, length - start);
                        encoding = bom == 2 ? "utf16" : bom == 3 ? "utf8-bom" : "utf8";
                    }
                    catch (DecoderFallbackException)
                    {
                        encoding = "legacy-or-invalid";
                        text = Encoding.Default.GetString(bytes, start, length - start);
                    }
                    foreach (string line in text.Split('\n').Skip(offset > bom ? 1 : 0))
                    {
                        string code = EventCode(line);
                        if (code == null) continue;
                        int seen;
                        eventCounts.TryGetValue(code, out seen);
                        eventCounts[code] = seen + 1;
                        DateTimeOffset time;
                        int timestampEnd = line.IndexOf(' ');
                        string timestamp = timestampEnd >= 20 && timestampEnd <= 40 &&
                            DateTimeOffset.TryParseExact(line.Substring(0, timestampEnd), "o",
                                CultureInfo.InvariantCulture, DateTimeStyles.None, out time) ? time.UtcDateTime.ToString("o") : null;
                        if (events.Count == 12) events.Dequeue();
                        events.Enqueue(new { timestamp, code });
                    }
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return new { source, encoding, events = events.ToArray(), eventCounts };
    }

    internal static string EventCode(string line)
    {
        if (line.Contains("capture binding: target-missing")) return "串流目标已停用或断开";
        if (line.Contains("capture binding: target-shared")) return "串流目标与其他屏幕复制";
        if (line.Contains("capture binding: source-mismatch")) return "串流目标的桌面源已变化";
        if (line.Contains("capture binding: capture-mismatch")) return "串流捕获位置与目标不符";
        if (line.Contains("topology recovery: host online")) return "拓扑重建后宿主在线";
        if (line.Contains("topology recovery: host pending")) return "拓扑重建后等待宿主";
        if (line.Contains("topology recovery: failed")) return "拓扑恢复失败";
        var encoder = Regex.Match(line, @"\b(nvenc|amf|amdvce|quicksync|qsv|x264|software)\b", RegexOptions.IgnoreCase);
        if (encoder.Success && (line.IndexOf("encoder", StringComparison.OrdinalIgnoreCase) >= 0 ||
            line.IndexOf("encoding", StringComparison.OrdinalIgnoreCase) >= 0))
        {
            string name = encoder.Value.ToLowerInvariant();
            string label = name == "nvenc" ? "NVENC" : name == "amf" || name == "amdvce" ? "AMF" :
                name == "quicksync" || name == "qsv" ? "QuickSync" : "x264 / 软件编码";
            if (Regex.IsMatch(line, @"\b(failed|failure|unsupported|not available|fallback)\b", RegexOptions.IgnoreCase))
                return "编码器失败或回退：" + label;
            if (Regex.IsMatch(line, @"\b(found|using|selected|creating|initialized)\b", RegexOptions.IgnoreCase))
                return "探测到编码器：" + label;
        }
        if (line.IndexOf("CLIENT CONNECTED", StringComparison.OrdinalIgnoreCase) >= 0) return "串流客户端已连接";
        if (line.IndexOf("CLIENT DISCONNECTED", StringComparison.OrdinalIgnoreCase) >= 0) return "串流客户端已断开";
        if (line.IndexOf("readiness timed out", StringComparison.OrdinalIgnoreCase) >= 0) return "流或声音就绪超时";
        if (line.IndexOf("old stream released", StringComparison.OrdinalIgnoreCase) >= 0) return "旧串流已释放";
        if (line.IndexOf("stream and audio ready", StringComparison.OrdinalIgnoreCase) >= 0) return "串流与声音已就绪";
        if (line.IndexOf("Fatal:", StringComparison.OrdinalIgnoreCase) >= 0) return "严重错误";
        if (line.IndexOf("Error:", StringComparison.OrdinalIgnoreCase) >= 0) return "运行错误";
        if (line.IndexOf("Warning:", StringComparison.OrdinalIgnoreCase) >= 0) return "运行警告";
        return null;
    }
}
