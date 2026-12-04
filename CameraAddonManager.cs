using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

internal sealed class CameraAddonManager
{
    private static readonly Version PanelCompatibility = new Version(AppVersion.CameraCompatibilityNumber);
    internal const string HostPath = @"virtual-camera\Host\bin\Release\net8.0-windows\TabletCameraHost.exe";
    internal const string ComPath = @"virtual-camera\Source\VCamNetSampleSource.comhost.dll";
    internal const string ArchiveName = "TabletDisplay-VirtualCamera-win-x64.zip";
    private static readonly Uri OfficialReleases = new Uri("https://api.github.com/repos/XIA020/screen-extension/releases");
    // The 0.3 panel retains the existing camera process and frame protocol.
    private static readonly Version LegacyCameraContract = new Version(0, 2, 0);
    private readonly object sync = new object();
    private readonly string appDirectory, temporaryRoot;
    private readonly Uri releases;
    private readonly Action<string, string> install;
    private readonly bool fixture;
    private volatile bool ready;
    private string state, message, installation;
    private long received, total;
    private bool busy;

    internal CameraAddonManager(string appDirectory)
        : this(appDirectory, OfficialReleases, Path.GetTempPath(), null) { }

    internal CameraAddonManager(string appDirectory, Uri releases, string temporaryRoot, Action<string, string> installer)
    {
        fixture = installer != null;
        if (fixture && (releases.Scheme != "http" || releases.Host != "127.0.0.1" || releases.UserInfo.Length != 0))
            throw new ArgumentException("Fixture releases must use IPv4 loopback.");
        if (!fixture && releases != OfficialReleases)
            throw new ArgumentException("Expected the official release catalog.");
        this.appDirectory = appDirectory;
        this.temporaryRoot = temporaryRoot;
        this.releases = releases;
        install = installer ?? StartInstaller;
        RefreshInstallation();
    }

    internal bool Ready { get { return ready; } }

    private bool HasComponent()
    {
        return File.Exists(Path.Combine(appDirectory, HostPath)) && File.Exists(Path.Combine(appDirectory, ComPath));
    }

    private bool HasReceipt()
    {
        return File.Exists(Path.Combine(appDirectory, "virtual-camera-addon.json"));
    }

    private void RefreshInstallation()
    {
        ready = HasComponent();
        installation = ready ? (HasReceipt() ? "addon" : "legacy") : null;
        state = ready ? "installed" : "not-installed";
        message = ready ? "" : "虚拟摄像头组件默认未安装，可按需下载安装";
    }

    internal object Describe()
    {
        lock (sync)
            return new { state = state, message = message, installation = installation, busy = busy, received = received, total = total };
    }

    internal void BeginInstall()
    {
        lock (sync)
        {
            if (ready || busy) return;
            received = total = 0;
            busy = true;
            Update("checking", "正在检查正式发布渠道…");
            ThreadPool.QueueUserWorkItem(_ => RunInstall());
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
                    if (matches.Count != 1) throw new InvalidDataException("摄像头组件的 SHA-256 校验和缺失、无效或重复。");
                    string expected = matches[0].Groups[1].Value;
                    if (temporary == null)
                    {
                        temporary = Path.Combine(temporaryRoot, "TabletDisplay-Camera-" + Guid.NewGuid().ToString("N"));
                        Directory.CreateDirectory(temporary);
                    }
                    string local = Path.Combine(temporary, ArchiveName);
                    Update("downloading", "正在下载摄像头组件…");
                    using (var output = new FileStream(local, FileMode.CreateNew, FileAccess.Write))
                        Receive(AssetUri(archive), output, 64 * 1024 * 1024, true);
                    Update("verifying", "正在校验组件 SHA-256 和兼容版本…");
                    using (var input = File.OpenRead(local))
                    using (var sha = SHA256.Create())
                    {
                        string actual = BitConverter.ToString(sha.ComputeHash(input)).Replace("-", "");
                        if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("摄像头组件的 SHA-256 不匹配，已中止安装。");
                    }
                    if (!SupportsCurrentPanel(local))
                    {
                        File.Delete(local);
                        Update("checking", "正在查找兼容的正式摄像头组件…");
                        continue;
                    }
                    Update("installing", "正在安装摄像头组件，请确认 Windows 管理员授权…");
                    install(local, expected);
                    if (!HasComponent() || !HasReceipt())
                        throw new InvalidDataException("安装结束后未找到完整的摄像头组件和安装凭证。");
                    lock (sync) RefreshInstallation();
                    return;
                }
                if (records.Length < 30) break;
            }
            Update("unavailable", "正式发布渠道暂无兼容的可下载摄像头组件包。");
        }
        catch (WebException error)
        {
            if (error.Response != null) error.Response.Dispose();
            Update("unavailable", error.Response == null
                ? "当前离线或网络请求超时，无法获取摄像头组件。"
                : "正式发布渠道暂时无法访问，请稍后重试。");
        }
        catch (Win32Exception error)
        {
            Update("error", error.NativeErrorCode == 1223 ? "已取消管理员授权，可重试安装。" : "无法启动摄像头安装程序，请重试。");
        }
        catch (InvalidDataException error) { Update("error", error.Message); }
        catch (Exception error)
        {
            Trace.TraceError("Camera add-on: {0}", error);
            Update("error", "摄像头组件处理失败，请检查下载内容和安装目录后重试。");
        }
        finally
        {
            try { if (temporary != null && Directory.Exists(temporary)) Directory.Delete(temporary, true); }
            catch (IOException) { Update("error", "无法清理摄像头组件下载临时目录。"); }
            catch (UnauthorizedAccessException) { Update("error", "无法清理摄像头组件下载临时目录。"); }
            finally { lock (sync) busy = false; }
        }
    }

    private static Asset FindAsset(Release release, string name)
    {
        Asset found = null;
        foreach (var candidate in release.assets)
        {
            if (candidate == null || candidate.name != name) continue;
            if (found != null) throw new InvalidDataException("正式发布渠道的摄像头资产重名，已中止安装。");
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
            throw new InvalidDataException("摄像头组件资产地址不属于授权发布渠道。");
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
            if (!AllowedUri(uri)) throw new InvalidDataException("摄像头下载重定向到未授权地址。");
            var request = (HttpWebRequest)WebRequest.Create(uri);
            request.UserAgent = "TabletDisplay-CameraAddon";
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
                    throw new InvalidDataException("摄像头下载响应无效。");
                uri = next;
            }
        }
        throw new InvalidDataException("摄像头下载重定向次数过多。");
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
            if (response.ContentLength > limit) throw new InvalidDataException("摄像头下载响应超出大小限制。");
            if (reportProgress) lock (sync) { total = Math.Max(0, response.ContentLength); received = 0; }
            byte[] buffer = new byte[65536];
            int written = 0, count;
            while ((count = input.Read(buffer, 0, buffer.Length)) != 0)
            {
                written += count;
                if (written > limit) throw new InvalidDataException("摄像头下载响应超出大小限制。");
                output.Write(buffer, 0, count);
                if (reportProgress) lock (sync) received = written;
            }
        }
    }

    private static bool SupportsCurrentPanel(string archive)
    {
        using (var zip = ZipFile.OpenRead(archive))
        {
            var entry = zip.GetEntry("virtual-camera-addon-manifest.json");
            if (entry == null || entry.Length > 65536) throw new InvalidDataException("摄像头组件清单缺失或无效。");
            using (var reader = new StreamReader(entry.Open()))
            {
                var manifest = new JavaScriptSerializer().Deserialize<Manifest>(reader.ReadToEnd());
                Version lower, upper, component;
                if (manifest == null || manifest.schemaVersion != 1 ||
                    !Version.TryParse(manifest.version, out component) ||
                    !Version.TryParse(manifest.minPanelVersion, out lower) ||
                    !Version.TryParse(manifest.maxPanelVersion, out upper) || lower > upper)
                    throw new InvalidDataException("摄像头组件版本清单无效。");
                return manifest.architecture == "win-x64" &&
                    (lower <= PanelCompatibility && PanelCompatibility <= upper ||
                     PanelCompatibility.Major == 0 && PanelCompatibility.Minor == 3 &&
                     lower <= LegacyCameraContract && LegacyCameraContract <= upper);
            }
        }
    }

    private void StartInstaller(string archive, string sha256)
    {
        string script = Path.Combine(appDirectory, "Install-VirtualCameraAddon.ps1");
        if (!File.Exists(script)) throw new InvalidDataException("控制台缺少摄像头安装入口，请重新安装控制台。");
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
            Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"" + script +
                "\" -AddonArchive \"" + archive + "\" -ExpectedSha256 " + sha256 + " -PanelVersion " + AppVersion.CameraCompatibilityNumber + " -FromOfficialRelease",
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden
        };
        using (var process = Process.Start(start))
        {
            process.WaitForExit();
            if (process.ExitCode == 3010) throw new InvalidDataException("桌面运行时要求重启 Windows。重启后可重试安装摄像头组件。");
            if (process.ExitCode != 0) throw new InvalidDataException("摄像头组件安装失败（退出码 " + process.ExitCode + "），可重试。");
        }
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

    private sealed class Manifest
    {
        public int schemaVersion { get; set; }
        public string version { get; set; }
        public string minPanelVersion { get; set; }
        public string maxPanelVersion { get; set; }
        public string architecture { get; set; }
    }
}
