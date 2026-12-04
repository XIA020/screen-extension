using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

internal sealed class MicAddonManager
{
    internal const string AddonId = "tablet-display-virtual-mic";
    internal const int ExpectedSchemaVersion = 1;
    internal const int ExpectedAbiVersion = 1;
    internal const int ExpectedWireVersion = 1;
    internal const string DllRelativePath = @"virtual-mic\TabletDisplay.MicAddon.dll";
    internal const string ManifestRelativePath = @"virtual-mic\manifest.json";
    internal const string LicenseRelativePath = @"virtual-mic\LICENSE";
    internal const string ReceiptFileName = "virtual-mic-addon.json";
    internal const string ArchiveName = "TabletDisplay-VirtualMic-win-x64.zip";

    private static readonly Version CurrentPanelVersion = AppVersion.Current;
    private static readonly Uri OfficialReleases = new Uri("https://api.github.com/repos/XIA020/screen-extension/releases");

    private readonly object sync = new object();
    private readonly string appDirectory, temporaryRoot;
    private readonly Uri releases;
    private readonly Action<string, string> installAction;
    private readonly Action uninstallAction;
    private readonly Func<bool> canModifyAddon;
    private readonly bool fixture;

    private volatile bool ready;
    private string state, message, installedVersion;
    private long received, total;
    private bool busy;
    private Assembly loadedAssembly;
    private string loadedDllSha256;

    internal MicAddonManager(string appDirectory, Func<bool> canModifyAddon = null)
        : this(appDirectory, OfficialReleases, Path.GetTempPath(), null, null, canModifyAddon)
    {
    }

    internal MicAddonManager(
        string appDirectory,
        Uri releases,
        string temporaryRoot,
        Action<string, string> installer,
        Action uninstaller = null,
        Func<bool> canModifyAddon = null)
    {
        fixture = installer != null || uninstaller != null;
        if (fixture && releases != null && (releases.Scheme != "http" || releases.Host != "127.0.0.1" || releases.UserInfo.Length != 0))
            throw new ArgumentException("Fixture releases must use IPv4 loopback.");
        if (!fixture && releases != OfficialReleases)
            throw new ArgumentException("Expected the official release catalog.");
        this.appDirectory = appDirectory;
        this.temporaryRoot = temporaryRoot;
        this.releases = releases ?? OfficialReleases;
        this.installAction = installer ?? StartInstaller;
        this.uninstallAction = uninstaller ?? StartUninstaller;
        this.canModifyAddon = canModifyAddon ?? (() => true);
        RefreshInstallation();
    }

    internal bool Ready { get { return ready; } }

    internal string PackageState
    {
        get
        {
            lock (sync)
            {
                if (ready) return "installed";
                if (state == "error") return "error";
                return "not-installed";
            }
        }
    }

    internal string InstalledVersion
    {
        get { lock (sync) return installedVersion; }
    }

    internal static bool HasLocalSteamMicDriver()
    {
        try
        {
            string commonX86 = Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFilesX86);
            if (string.IsNullOrWhiteSpace(commonX86)) return false;
            string dir = Path.Combine(commonX86, @"Steam\drivers\Windows10\x64");
            return File.Exists(Path.Combine(dir, "SteamStreamingMicrophone.inf")) &&
                File.Exists(Path.Combine(dir, "SteamStreamingMicrophone.sys")) &&
                File.Exists(Path.Combine(dir, "steamstreamingmicrophone.cat"));
        }
        catch (Exception) { return false; }
    }

    internal static object DescribeDriverGuidance()
    {
        return new
        {
            hasLocalSteamDriver = HasLocalSteamMicDriver(),
            vbCableUrl = "https://vb-audio.com/Cable/",
            steamUrl = "https://store.steampowered.com/",
            notice = "出于驱动许可合规要求，麦克风插件不打包第三方虚拟声卡驱动；支持自动识别已有 Steam Streaming Microphone 或独立 VB-Audio Cable A/B，不触碰声音跟随使用的标准 VB-CABLE。"
        };
    }

    internal bool RefreshInstallation()
    {
        lock (sync)
        {
            string version, sha;
            if (TryVerifyInstalledPackage(out version, out sha))
            {
                ready = true;
                installedVersion = version;
                state = "installed";
                message = "";
                return true;
            }
            ready = false;
            installedVersion = null;
            loadedAssembly = null;
            loadedDllSha256 = null;
            if (!busy)
            {
                state = "not-installed";
                message = "轻量化麦克风插件默认未安装，可按需安装。";
            }
            return false;
        }
    }

    internal Assembly EnsureAddonAssemblyLoaded()
    {
        lock (sync)
        {
            string version, expectedSha;
            if (!TryVerifyInstalledPackage(out version, out expectedSha))
            {
                ready = false;
                installedVersion = null;
                loadedAssembly = null;
                loadedDllSha256 = null;
                return null;
            }
            if (loadedAssembly != null && string.Equals(loadedDllSha256, expectedSha, StringComparison.OrdinalIgnoreCase))
                return loadedAssembly;

            string dllPath = Path.Combine(appDirectory, DllRelativePath);
            byte[] bytes = File.ReadAllBytes(dllPath);
            string actualSha = ComputeSha256(bytes);
            if (!string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("麦克风插件二进制校验和与清单不一致。");

            // Load from bytes so the DLL file is not held locked on disk during upgrades/uninstalls.
            loadedAssembly = Assembly.Load(bytes);
            loadedDllSha256 = actualSha;
            ready = true;
            installedVersion = version;
            return loadedAssembly;
        }
    }

    internal void UnloadReferences()
    {
        lock (sync)
        {
            loadedAssembly = null;
            loadedDllSha256 = null;
        }
    }

    internal object Describe()
    {
        lock (sync)
        {
            return new
            {
                state = state,
                packageState = ready ? "installed" : (state == "error" ? "error" : "not-installed"),
                version = installedVersion,
                abiVersion = ExpectedAbiVersion,
                wireVersion = ExpectedWireVersion,
                message = message,
                busy = busy,
                received = received,
                total = total,
                driverGuidance = DescribeDriverGuidance()
            };
        }
    }

    internal bool BeginInstall()
    {
        lock (sync)
        {
            if (ready || busy) return false;
            if (!canModifyAddon())
            {
                state = "error";
                message = "请先停止当前麦克风采集会话，再执行安装。";
                return false;
            }
            received = total = 0;
            busy = true;
            Update("checking", "正在检查正式发布渠道…");
            ThreadPool.QueueUserWorkItem(_ => RunInstall());
            return true;
        }
    }

    internal bool BeginUninstall()
    {
        lock (sync)
        {
            if (!ready || busy) return false;
            if (!canModifyAddon())
            {
                state = "error";
                message = "麦克风正在采集中，请先关闭麦克风再卸载插件。";
                return false;
            }
            busy = true;
            Update("uninstalling", "正在卸载麦克风插件，请确认 Windows 管理员授权…");
            ThreadPool.QueueUserWorkItem(_ => RunUninstall());
            return true;
        }
    }

    private void Update(string nextState, string nextMessage)
    {
        lock (sync)
        {
            state = nextState;
            message = nextMessage;
        }
    }

    private bool TryVerifyInstalledPackage(out string version, out string dllSha256)
    {
        version = null;
        dllSha256 = null;
        try
        {
            string dllPath = Path.Combine(appDirectory, DllRelativePath);
            string manifestPath = Path.Combine(appDirectory, ManifestRelativePath);
            string receiptPath = Path.Combine(appDirectory, ReceiptFileName);
            if (!File.Exists(dllPath) || !File.Exists(manifestPath) || !File.Exists(receiptPath))
                return false;

            var serializer = new JavaScriptSerializer();
            var manifest = serializer.Deserialize<Manifest>(File.ReadAllText(manifestPath, Encoding.UTF8));
            if (!ValidateManifest(manifest, CurrentPanelVersion)) return false;

            string expectedDllSha = null;
            if (manifest.files != null)
            {
                foreach (var entry in manifest.files)
                {
                    if (entry != null && string.Equals(entry.path, "TabletDisplay.MicAddon.dll", StringComparison.OrdinalIgnoreCase))
                    {
                        expectedDllSha = entry.sha256;
                        break;
                    }
                }
            }
            if (string.IsNullOrWhiteSpace(expectedDllSha) || !Regex.IsMatch(expectedDllSha, @"\A[0-9a-fA-F]{64}\z"))
                return false;

            string actualSha = ComputeFileSha256(dllPath);
            if (!string.Equals(actualSha, expectedDllSha, StringComparison.OrdinalIgnoreCase))
                return false;

            version = manifest.version;
            dllSha256 = actualSha;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static bool ValidateManifest(Manifest manifest, Version panelVersion)
    {
        if (manifest == null) return false;
        Version lower, upper, addonVer;
        if (manifest.schemaVersion != ExpectedSchemaVersion ||
            !string.Equals(manifest.id, AddonId, StringComparison.Ordinal) ||
            !string.Equals(manifest.arch, "x64", StringComparison.Ordinal) ||
            manifest.abiVersion != ExpectedAbiVersion ||
            manifest.wireVersion != ExpectedWireVersion ||
            !Version.TryParse(manifest.version, out addonVer) ||
            !Version.TryParse(manifest.minPanelVersion, out lower) ||
            !Version.TryParse(manifest.maxPanelVersion, out upper) ||
            lower > upper ||
            panelVersion == null)
            return false;
        return lower <= panelVersion && panelVersion <= upper;
    }

    private void RunInstall()
    {
        string temporary = null;
        try
        {
            for (int page = 1; page <= 10; page++)
            {
                var uri = new UriBuilder(releases) { Query = "per_page=30&page=" + page }.Uri;
                var records = new JavaScriptSerializer().Deserialize<Release[]>(ReadText(uri, 2 * 1024 * 1024));
                if (records == null) throw new InvalidDataException("正式发布渠道返回的版本清单无效。");
                foreach (var release in records)
                {
                    Version releaseVersion;
                    if (release == null || release.draft != false || release.prerelease != false || release.assets == null ||
                        !ReleaseUpdateManager.TryStableVersion(release.tag_name, out releaseVersion)) continue;
                    var archive = FindAsset(release, ArchiveName);
                    if (archive == null) continue;
                    var sums = FindAsset(release, "SHA256SUMS.txt");
                    if (sums == null) throw new InvalidDataException("正式发布资产缺少 SHA256SUMS.txt，已中止安装。");
                    var matches = Regex.Matches(ReadText(AssetUri(sums), 256 * 1024),
                        @"(?m)^([a-fA-F0-9]{64})[ \t]+\*?" + Regex.Escape(ArchiveName) + @"[ \t]*\r?$");
                    if (matches.Count != 1) throw new InvalidDataException("麦克风插件的 SHA-256 校验和缺失、无效或重复。");
                    string expected = matches[0].Groups[1].Value;
                    if (temporary == null)
                    {
                        temporary = Path.Combine(temporaryRoot, "TabletDisplay-MicAddon-" + Guid.NewGuid().ToString("N"));
                        Directory.CreateDirectory(temporary);
                    }
                    string local = Path.Combine(temporary, ArchiveName);
                    Update("downloading", "正在下载麦克风插件…");
                    using (var output = new FileStream(local, FileMode.CreateNew, FileAccess.Write))
                        Receive(AssetUri(archive), output, 16 * 1024 * 1024, true);
                    Update("verifying", "正在校验麦克风插件 SHA-256 与版本兼容性…");
                    string actual = ComputeFileSha256(local);
                    if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("麦克风插件的 SHA-256 不匹配，已中止安装。");
                    if (!SupportsCurrentPanel(local))
                    {
                        File.Delete(local);
                        Update("checking", "正在查找兼容的正式麦克风插件…");
                        continue;
                    }
                    Update("installing", "正在安装麦克风插件，请确认 Windows 管理员授权…");
                    installAction(local, expected);
                    if (!RefreshInstallation())
                        throw new InvalidDataException("安装结束后未找到完整的麦克风插件与安装凭证。");
                    return;
                }
                if (records.Length < 30) break;
            }
            Update("unavailable", "正式发布渠道暂无兼容的可下载麦克风插件包。");
        }
        catch (WebException error)
        {
            if (error.Response != null) error.Response.Dispose();
            Update("unavailable", error.Response == null
                ? "当前离线或网络请求超时，无法获取麦克风插件。"
                : "正式发布渠道暂时无法访问，请稍后重试。");
        }
        catch (Win32Exception error)
        {
            Update("error", error.NativeErrorCode == 1223 ? "已取消管理员授权，可重试安装。" : "无法启动麦克风插件安装程序，请重试。");
        }
        catch (InvalidDataException error) { Update("error", error.Message); }
        catch (Exception error)
        {
            Trace.TraceError("Mic add-on install: {0}", error);
            Update("error", "麦克风插件处理失败，请检查下载内容和安装目录后重试。");
        }
        finally
        {
            try { if (temporary != null && Directory.Exists(temporary)) Directory.Delete(temporary, true); }
            catch (IOException) { Update("error", "无法清理麦克风插件下载临时目录。"); }
            catch (UnauthorizedAccessException) { Update("error", "无法清理麦克风插件下载临时目录。"); }
            finally { lock (sync) busy = false; }
        }
    }

    private void RunUninstall()
    {
        try
        {
            if (!canModifyAddon())
                throw new InvalidDataException("麦克风正在采集中，请先关闭麦克风再卸载插件。");
            UnloadReferences();
            uninstallAction();
            lock (sync)
            {
                ready = false;
                installedVersion = null;
                state = "not-installed";
                message = "已卸载麦克风插件（虚拟声卡驱动与声音跟随配置均已保留）。";
            }
        }
        catch (Win32Exception error)
        {
            Update("error", error.NativeErrorCode == 1223 ? "已取消管理员授权，插件保留未卸载。" : "无法启动麦克风插件卸载程序。");
        }
        catch (InvalidDataException error) { Update("error", error.Message); }
        catch (Exception error)
        {
            Trace.TraceError("Mic add-on uninstall: {0}", error);
            Update("error", "麦克风插件卸载失败，请重试。");
        }
        finally
        {
            lock (sync) busy = false;
        }
    }

    private static Asset FindAsset(Release release, string name)
    {
        Asset found = null;
        foreach (var candidate in release.assets)
        {
            if (candidate == null || candidate.name != name) continue;
            if (found != null) throw new InvalidDataException("正式发布渠道的麦克风插件资产重名，已中止安装。");
            found = candidate;
        }
        return found;
    }

    private Uri AssetUri(Asset asset)
    {
        Uri uri;
        if (!Uri.TryCreate(asset.browser_download_url, UriKind.Absolute, out uri) ||
            !AllowedUri(uri) || (!fixture && (uri.Host != "github.com" ||
                !uri.AbsolutePath.StartsWith("/XIA020/screen-extension/releases/download/", StringComparison.OrdinalIgnoreCase))))
            throw new InvalidDataException("麦克风插件资产地址不属于授权发布渠道。");
        return uri;
    }

    private bool AllowedUri(Uri uri)
    {
        if (uri.UserInfo.Length != 0) return false;
        if (fixture) return uri.Scheme == "http" && uri.Host == releases.Host && uri.Port == releases.Port;
        return uri.Scheme == "https" && uri.IsDefaultPort && (uri.Host == "api.github.com" ||
            uri.Host == "github.com" || uri.Host == "release-assets.githubusercontent.com" ||
            uri.Host == "objects.githubusercontent.com");
    }

    private HttpWebResponse Open(Uri uri)
    {
        for (int redirects = 0; redirects <= 5; redirects++)
        {
            if (!AllowedUri(uri)) throw new InvalidDataException("麦克风插件下载重定向到未授权地址。");
            var request = (HttpWebRequest)WebRequest.Create(uri);
            request.UserAgent = "TabletDisplay-MicAddon";
            request.AllowAutoRedirect = false;
            request.Timeout = request.ReadWriteTimeout = 10000;
            if (fixture) request.Proxy = null;
            var response = (HttpWebResponse)request.GetResponse();
            if (response.StatusCode == HttpStatusCode.OK) return response;
            using (response)
            {
                int status = (int)response.StatusCode;
                Uri next;
                if (status < 300 || status >= 400 ||
                    !Uri.TryCreate(uri, response.Headers["Location"], out next))
                    throw new InvalidDataException("麦克风插件下载响应无效。");
                uri = next;
            }
        }
        throw new InvalidDataException("麦克风插件下载重定向次数过多。");
    }

    private string ReadText(Uri uri, int maximum)
    {
        using (var output = new MemoryStream())
        {
            Receive(uri, output, maximum, false);
            return Encoding.UTF8.GetString(output.ToArray()).TrimStart('\uFEFF');
        }
    }

    private void Receive(Uri uri, Stream output, int limit, bool reportProgress)
    {
        using (var response = Open(uri))
        using (var input = response.GetResponseStream())
        {
            if (response.ContentLength > limit) throw new InvalidDataException("麦克风插件下载响应超出大小限制。");
            if (reportProgress) lock (sync) { total = Math.Max(0, response.ContentLength); received = 0; }
            byte[] buffer = new byte[65536];
            int written = 0, count;
            while ((count = input.Read(buffer, 0, buffer.Length)) != 0)
            {
                written += count;
                if (written > limit) throw new InvalidDataException("麦克风插件下载响应超出大小限制。");
                output.Write(buffer, 0, count);
                if (reportProgress) lock (sync) received = written;
            }
        }
    }

    private static bool SupportsCurrentPanel(string archive)
    {
        using (var zip = ZipFile.OpenRead(archive))
        {
            var entry = zip.GetEntry("manifest.json");
            if (entry == null || entry.Length > 65536) throw new InvalidDataException("麦克风插件清单缺失或无效。");
            using (var reader = new StreamReader(entry.Open(), Encoding.UTF8))
            {
                var manifest = new JavaScriptSerializer().Deserialize<Manifest>(reader.ReadToEnd());
                return ValidateManifest(manifest, CurrentPanelVersion);
            }
        }
    }

    private void StartInstaller(string archive, string sha256)
    {
        string script = Path.Combine(appDirectory, "Install-VirtualMicAddon.ps1");
        if (!File.Exists(script)) throw new InvalidDataException("控制台缺少麦克风插件安装入口，请重新安装控制台。");
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
            Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"" + script +
                "\" -AddonArchive \"" + archive + "\" -ExpectedSha256 " + sha256 + " -PanelVersion " + AppVersion.Current.ToString() + " -FromOfficialRelease",
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden
        };
        using (var process = Process.Start(start))
        {
            process.WaitForExit();
            if (process.ExitCode != 0) throw new InvalidDataException("麦克风插件安装失败（退出码 " + process.ExitCode + "），可重试。");
        }
    }

    private void StartUninstaller()
    {
        string script = Path.Combine(appDirectory, "Install-VirtualMicAddon.ps1");
        if (!File.Exists(script)) throw new InvalidDataException("控制台缺少麦克风插件卸载入口。");
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
            Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"" + script + "\" -Uninstall",
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden
        };
        using (var process = Process.Start(start))
        {
            process.WaitForExit();
            if (process.ExitCode != 0) throw new InvalidDataException("麦克风插件卸载失败（退出码 " + process.ExitCode + "）。");
        }
    }

    private static string ComputeFileSha256(string path)
    {
        using (var stream = File.OpenRead(path))
        using (var sha = SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
    }

    private static string ComputeSha256(byte[] data)
    {
        using (var sha = SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "");
    }

    private sealed class Release
    {
        public string tag_name { get; set; }
        public bool? draft { get; set; }
        public bool? prerelease { get; set; }
        public Asset[] assets { get; set; }
    }

    private sealed class Asset
    {
        public string name { get; set; }
        public string browser_download_url { get; set; }
    }

    internal sealed class ManifestFile
    {
        public string path { get; set; }
        public string sha256 { get; set; }
    }

    internal sealed class Manifest
    {
        public string id { get; set; }
        public int schemaVersion { get; set; }
        public string arch { get; set; }
        public string version { get; set; }
        public string minPanelVersion { get; set; }
        public string maxPanelVersion { get; set; }
        public int abiVersion { get; set; }
        public int wireVersion { get; set; }
        public ManifestFile[] files { get; set; }
    }
}
