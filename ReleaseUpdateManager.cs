using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

internal sealed class ReleaseUpdateManager : IDisposable
{
    private const string Repository = "/XIA020/screen-extension/releases";
    private const string SumsName = "SHA256SUMS.txt";
    private const string DownloadPrefix = "TabletDisplay-Update-";
    private const int PackageLimit = 512 * 1024 * 1024;
    private static readonly Uri Official = new Uri("https://api.github.com/repos" + Repository + "?per_page=100");
    private const string BetaPath = "/files/screen-extension/";
    private static readonly Uri OfficialPrimary = new Uri("https://dl.xcbkyd.top" + BetaPath + "latest.json");
    private static readonly Uri BetaCatalog = new Uri("https://dl.xcbkyd.top" + BetaPath + "beta.json");
    private const string PackagePattern = @"TabletDisplay-Setup(?:-(?:win(?:dows)?-)?(?:x64|amd64))?\.exe";
    private static readonly Regex PackageName = new Regex(
        @"\A" + PackagePattern + @"\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private readonly object gate = new object();
    private readonly Uri catalog;
    private readonly string tempRoot;
    private readonly Func<bool> streaming;
    private readonly Func<string, Process> launch;
    private readonly bool fixture;
    private readonly string ignoredPath;
    private readonly Action<string> onNewReleaseAvailable;
    private readonly HashSet<string> notified = new HashSet<string>();
    private bool busy, disposed;
    private string state = "idle", message = "等待检查更新";
    private string deferred, ignored;
    private Release release;
    private Download staged;
    private long received, total;

    internal ReleaseUpdateManager(Func<bool> streaming, Action<string> onNewReleaseAvailable = null)
        : this(Official, Path.GetTempPath(), streaming, null, onNewReleaseAvailable) { }

    internal ReleaseUpdateManager(Uri catalog, string tempRoot, Func<bool> streaming, Func<string, Process> launch,
        Action<string> onNewReleaseAvailable = null)
    {
        fixture = launch != null;
        if (fixture ? !IsLoopback(catalog) : !Official.Equals(catalog))
            throw new ArgumentException("Invalid release catalog.");
        this.catalog = catalog;
        this.tempRoot = tempRoot;
        this.streaming = streaming;
        this.launch = launch ?? StartSetup;
        this.onNewReleaseAvailable = onNewReleaseAvailable;
        ignoredPath = Path.Combine(fixture ? tempRoot : Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TabletDisplay"), "ignored-update.txt");
        try { ignored = File.ReadAllText(ignoredPath, Encoding.UTF8).Trim(); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private bool ShouldRemind()
    {
        return release != null && deferred != release.Tag && ignored != release.Tag &&
            state != "installing" && state != "complete";
    }

    internal object Describe()
    {
        lock (gate)
            return new {
                state, message, busy, received, total,
                currentVersion = AppVersion.Number,
                currentChannel = AppVersion.Channel,
                newVersion = release == null ? null : release.Tag,
                publishedAt = release == null ? null : release.PublishedAt,
                notes = release == null ? null : release.Notes,
                windowsAsset = release == null ? null : release.Package.name,
                androidVersion = release == null ? null : release.AndroidVersion,
                androidHint = release == null || release.AndroidVersion == null ? null :
                    "在 Android 设备上覆盖安装同签名 APK，以保留配对和数据。",
                remind = ShouldRemind(),
                ignored = release != null && ignored == release.Tag,
                offerChannel = release == null ? null : (release.IsBeta ? "beta" : "stable"),
                source = release == null ? null : release.Source,
                canApply = !busy && release != null && state != "installing" && state != "complete"
            };
    }

    internal void BeginCheck(bool manual, bool beta = false)
    {
        beta = manual && beta;
        lock (gate)
        {
            if (disposed || (state == "installing" || state == "complete")) return;
            if (manual)
            {
                deferred = ignored = null;
                try { File.Delete(ignoredPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            if (busy) return;
            busy = true;
            SetStatus("checking", beta ? "正在检查内测发布渠道…" : "正在检查正式发布渠道…");
            ThreadPool.QueueUserWorkItem(_ => {
                if (!manual && !fixture) CleanExpiredDownloads();
                Check(beta, manual);
            });
        }
    }

    internal void Defer(string version)
    {
        lock (gate)
        {
            if (!MatchesRelease(version) || busy || (state == "installing" || state == "complete")) return;
            deferred = release.Tag;
        }
    }

    internal void BeginApply(string version)
    {
        lock (gate)
        {
            if (disposed || busy || state == "installing" || state == "complete" || !MatchesRelease(version)) return;
            busy = true;
            deferred = null;
            received = total = 0;
            SetStatus(staged == null ? "downloading" : "verifying",
                staged == null ? "正在下载安装包和校验清单…" : "正在复核已下载的安装包…");
            ThreadPool.QueueUserWorkItem(_ => Apply());
        }
    }

    internal void Ignore(string version)
    {
        lock (gate)
        {
            if (disposed || !MatchesRelease(version) || busy || state == "installing" || state == "complete") return;
            ignored = release.Tag;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ignoredPath));
                File.WriteAllText(ignoredPath, ignored, new UTF8Encoding(false));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private bool MatchesRelease(string version)
    {
        return release != null && release.Tag == version;
    }

    private void Check(bool beta, bool manual)
    {
        Release found = null;
        string result, detail;
        bool stable = false, compatible = false;
        try
        {
            var serializer = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 };
            var primary = beta ? null : TryReadPrimary();
            var rows = beta ? new[] { ReadBeta(serializer) } : primary != null ? new[] { primary } :
                serializer.Deserialize<ReleaseRow[]>(ReadText(catalog, RequestKind.Catalog, 8 * 1024 * 1024, 5000));
            if (rows == null) throw new InvalidDataException();
            bool supportsWindowsX64 = Environment.Is64BitProcess &&
                SupportsUpdates(WindowsEnvironment.NativeArchitecture(), WindowsEnvironment.Build());
            foreach (var row in rows)
            {
                Version version;
                int betaNumber = 0;
                if (row == null || row.draft != false || row.prerelease != beta ||
                    !(beta ? TryBetaVersion(row.tag_name, out version, out betaNumber) :
                        TryStableVersion(row.tag_name, out version))) continue;
                stable = true;
                var assets = (row.assets ?? new Asset[0]).Where(asset => asset != null && asset.name != null).ToArray();
                var installers = assets.Where(asset => PackageName.IsMatch(asset.name)).ToArray();
                if (installers.Length != 1 || !supportsWindowsX64) continue;
                compatible = true;
                if (!IsNewer(version, betaNumber) || found != null && version <= found.Version) continue;
                var android = assets.FirstOrDefault(asset => asset.name.EndsWith(".apk", StringComparison.OrdinalIgnoreCase));
                var androidTag = android == null ? Match.Empty : Regex.Match(android.name, @"(?:^|[-_v])([0-9]+(?:\.[0-9]+){1,2})(?=[-_.])");
                DateTimeOffset published;
                found = new Release {
                    Version = version, Tag = beta ? row.tag_name.TrimStart('v') : version.ToString(), Notes = CleanNotes(row.body), Package = installers[0],
                    Checksum = assets.SingleOrDefault(asset => asset.name == SumsName),
                    PublishedAt = DateTimeOffset.TryParse(row.published_at, out published) ? published.ToString("o") : null,
                    AndroidVersion = primary != null ? primary.AndroidVersion :
                        android == null ? null : androidTag.Success ? androidTag.Groups[1].Value : version.ToString(),
                    IsBeta = beta, Source = beta ? "beta" : primary != null ? "primary" : "github",
                    ManifestHash = primary == null ? null : primary.ManifestHash
                };
            }
            result = found != null ? "available" : compatible ? "current" : "no-release";
            string channel = beta ? "内测" : "正式";
            detail = found != null ? "有可用的" + channel + "更新" : compatible ? (beta ? "当前已是该渠道最新版" : "当前已是最新版") :
                stable ? "暂无适用于 Windows x64 的" + channel + "安装包" : "暂无已发布的" + channel + "版";
        }
        catch (WebException error)
        {
            var response = error.Response as HttpWebResponse;
            if (response != null)
            {
                using (response) detail = (beta ? "内测" : "正式") + "发布渠道暂不可用（HTTP " + (int)response.StatusCode + "）";
                result = "unavailable";
            }
            else
            {
                result = "offline";
                detail = "当前离线或连接超时，无法检查更新";
            }
        }
        catch (Exception)
        {
            result = "unavailable";
            detail = (beta ? "内测" : "正式") + "发布渠道暂不可用，无法读取发布信息";
        }
        Download old = null;
        string notification = null;
        lock (gate)
        {
            if (disposed || found == null || release == null || !found.SameAssets(release))
            {
                old = staged;
                staged = null;
            }
            release = found;
            busy = false;
            if (staged != null)
                SetStatus("waiting-stream", "已校验，等待串流结束后覆盖安装");
            else
                SetStatus(result, detail);
            if (!disposed && !manual && onNewReleaseAvailable != null && ShouldRemind() && notified.Add(release.Tag))
                notification = release.Tag;
        }
        if (old != null) old.Cleanup();
        if (notification != null)
        {
            try { onNewReleaseAvailable(notification); }
            catch (Exception) { }
        }
    }

    private void Apply()
    {
        Download download = null;
        bool retain = false;
        Process installer = null;
        try
        {
            lock (gate) { download = staged; staged = null; }
            if (download == null)
            {
                if (release.Checksum == null) throw new UpdateError("发布缺少 SHA256SUMS.txt 校验清单");
                Uri sums = AssetUri(release.Checksum);
                Uri package = AssetUri(release.Package);
                download = new Download(tempRoot, release.Package.name);
                CopyAsset(sums, download.SumPath, 256 * 1024, 10000, false);
                download.ExpectedHash = ReadHash(File.ReadAllText(download.SumPath), release.Package.name);
                if (release.ManifestHash != null &&
                    !string.Equals(release.ManifestHash, download.ExpectedHash, StringComparison.OrdinalIgnoreCase))
                    throw new UpdateError("主源清单与 SHA256SUMS.txt 的安装包 SHA-256 不一致，已取消安装");
                CopyAsset(package, download.PackagePath, PackageLimit, 180000, true);
            }

            SetStatus("verifying", "正在验证 SHA-256 和安装包签名…");
            using (var file = new FileStream(download.PackagePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                using (var sha = SHA256.Create())
                {
                    var actual = BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "");
                    if (!string.Equals(actual, download.ExpectedHash, StringComparison.OrdinalIgnoreCase))
                        throw new UpdateError("安装包 SHA-256 校验失败，已取消安装");
                }
                bool hasEmbeddedSignature = VerifyPackage(file, download.PackagePath, release.Tag);
                VerifySignature(download.PackagePath, hasEmbeddedSignature);
                if (streaming())
                {
                    lock (gate)
                    {
                        if (disposed) return;
                        staged = download;
                        retain = true;
                        SetStatus("waiting-stream", "已校验，等待串流结束后覆盖安装");
                    }
                    return;
                }
                lock (gate)
                {
                    if (disposed) return;
                    SetStatus("installing", "正在启动安装程序，请在 Windows 中确认");
                }
                installer = launch(download.PackagePath);
            }
            if (installer != null)
            {
                using (installer)
                {
                    installer.WaitForExit();
                    if (installer.ExitCode != 0)
                        throw new UpdateError("安装未完成（退出码 " + installer.ExitCode + "），可以重试");
                }
            }
            SetStatus("complete", "安装程序已完成，请重新打开控制台");
        }
        catch (UpdateError error) { SetStatus("error", error.Message); }
        catch (Win32Exception error)
        {
            SetStatus("error", error.NativeErrorCode == 1223 ? "已取消安装，可以重试" : "无法启动安装程序，可以重试");
        }
        catch (WebException error)
        {
            if (error.Response != null) error.Response.Close();
            SetStatus("error", "下载安装包或校验清单失败，请检查网络后重试");
        }
        catch (Exception) { SetStatus("error", "更新未完成，无法读取或验证安装包，可以重试"); }
        finally
        {
            if (!retain && download != null) download.Cleanup();
            lock (gate) busy = false;
        }
    }

    private void SetStatus(string next, string detail)
    {
        lock (gate) { state = next; message = detail; }
    }

    internal static bool SupportsUpdates(string architecture, int build)
    {
        return WindowsEnvironment.SupportLevel(architecture, build, false) != "blocked";
    }

    private ReleaseRow TryReadPrimary()
    {
        try
        {
            var uri = fixture ? new Uri(catalog, "latest.json") : OfficialPrimary;
            var serializer = new JavaScriptSerializer { MaxJsonLength = 32 * 1024 };
            var body = serializer.DeserializeObject(ReadText(uri, RequestKind.Catalog, 32 * 1024, 3500))
                as Dictionary<string, object>;
            object schema;
            if (body == null || !body.TryGetValue("schemaVersion", out schema) || !(schema is int) || (int)schema != 1)
                return null;
            var manifest = serializer.ConvertToType<StableManifest>(body);
            Version version;
            if (manifest == null || manifest.schemaVersion != 1 || !TryStableVersion(manifest.version, out version) ||
                manifest.version != "v" + version || manifest.windows == null ||
                !PackageName.IsMatch(manifest.windows.asset ?? "")) return null;
            string hash = manifest.windows.sha256;
            if (hash != null && !Regex.IsMatch(hash, @"\A[0-9a-fA-F]{64}\z")) return null;
            var directory = new Uri(uri, manifest.version + "/");
            return new ReleaseRow {
                draft = false, prerelease = false, tag_name = manifest.version, body = manifest.notes,
                published_at = manifest.publishedAt,
                AndroidVersion = manifest.android == null || string.IsNullOrWhiteSpace(manifest.android.versionName)
                    ? null : manifest.android.versionName,
                ManifestHash = hash,
                assets = new[] { DirectoryAsset(directory, manifest.windows.asset), DirectoryAsset(directory, SumsName) }
            };
        }
        catch (WebException error)
        {
            if (error.Response != null) error.Response.Close();
        }
        catch (Exception) { }
        return null;
    }

    private ReleaseRow ReadBeta(JavaScriptSerializer serializer)
    {
        var uri = fixture ? new Uri(catalog, "beta.json") : BetaCatalog;
        var manifest = serializer.Deserialize<BetaManifest>(ReadText(uri, RequestKind.Catalog, 32 * 1024, 5000));
        Version version;
        int betaNumber;
        if (manifest == null || manifest.schemaVersion != 1 ||
            !TryBetaVersion(manifest.version, out version, out betaNumber) || !manifest.version.StartsWith("v", StringComparison.Ordinal))
            throw new InvalidDataException();
        var directory = new Uri(uri, manifest.version + "/");
        return new ReleaseRow {
            draft = false, prerelease = true, tag_name = manifest.version, body = manifest.notes,
            published_at = manifest.publishedAt,
            assets = new[] {
                DirectoryAsset(directory, "TabletDisplay-Setup.exe"), DirectoryAsset(directory, SumsName)
            }
        };
    }

    private static Asset DirectoryAsset(Uri directory, string name)
    {
        return new Asset { name = name, browser_download_url = new Uri(directory, name).AbsoluteUri };
    }

    internal static bool TryBetaVersion(string tag, out Version version, out int betaNumber)
    {
        version = null;
        betaNumber = 0;
        Match match = Regex.Match(tag ?? "", @"^v?([0-9]+\.[0-9]+\.[0-9]+)-beta\.([1-9][0-9]*)\z");
        return match.Success && TryStableVersion(match.Groups[1].Value, out version) &&
            int.TryParse(match.Groups[2].Value, out betaNumber) && betaNumber < int.MaxValue;
    }

    private static bool IsNewer(Version version, int betaNumber)
    {
        if (version != AppVersion.Current) return version > AppVersion.Current;
        Version current;
        int currentBeta;
        return TryBetaVersion(AppVersion.Number, out current, out currentBeta) &&
            (betaNumber == 0 || betaNumber > currentBeta);
    }

    internal static bool TryStableVersion(string tag, out Version version)
    {
        version = null;
        if (tag == null || !Regex.IsMatch(tag, @"^v?(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z"))
            return false;
        return Version.TryParse(tag.TrimStart('v').Split('+')[0], out version);
    }

    private static string CleanNotes(string raw)
    {
        string value = WebUtility.HtmlDecode((raw ?? "").Substring(0, Math.Min((raw ?? "").Length, 6000)));
        value = Regex.Replace(value, @"<!--.*?(?:-->|\z)|<[^>]*>", "", RegexOptions.Singleline);
        value = Regex.Replace(value, @"(?i)(?:https?://|mailto:)\S+|\b\S+@\S+\.[a-z]{2,}\b|\b(?:token|secret|password|api[_-]?key)\s*[:=]\s*\S+", "[已隐藏]");
        value = new string(value.Where(ch => ch == '\n' || !char.IsControl(ch) &&
            char.GetUnicodeCategory(ch) != System.Globalization.UnicodeCategory.Format).ToArray()).Trim();
        return value.Length <= 1600 ? value : value.Substring(0, 1600) + "…";
    }

    private enum RequestKind { Catalog, Asset }

    private Uri AssetUri(Asset asset)
    {
        Uri uri;
        if (!Uri.TryCreate(asset.browser_download_url, UriKind.Absolute, out uri) ||
            !Allowed(uri, RequestKind.Asset, 0) ||
            !fixture && !uri.AbsolutePath.EndsWith("/" + asset.name, StringComparison.Ordinal))
            throw new UpdateError("发布文件的下载地址不受信任");
        return uri;
    }

    private static bool IsLoopback(Uri uri)
    {
        return uri != null && uri.IsAbsoluteUri && uri.Scheme == "http" &&
            uri.Host == "127.0.0.1" && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0;
    }

    private bool Allowed(Uri uri, RequestKind kind, int redirect)
    {
        if (fixture) return IsLoopback(uri) && uri.Port == catalog.Port;
        if (uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            return false;
        if (kind == RequestKind.Catalog) return OfficialPrimary.Equals(uri) || Official.Equals(uri) || BetaCatalog.Equals(uri);
        if (uri.Host == BetaCatalog.Host && redirect == 0 && uri.Query.Length == 0)
            return Regex.IsMatch(uri.AbsolutePath, @"^" + Regex.Escape(BetaPath) +
                @"v[0-9]+\.[0-9]+\.[0-9]+/(?:" + PackagePattern + @"|SHA256SUMS\.txt)\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ||
                Regex.IsMatch(uri.AbsolutePath, @"^" + Regex.Escape(BetaPath) +
                    @"v[0-9]+\.[0-9]+\.[0-9]+-beta\.[1-9][0-9]*/(?:TabletDisplay-Setup\.exe|SHA256SUMS\.txt)\z");
        if (uri.Host == "github.com")
            return uri.AbsolutePath.StartsWith(Repository + "/download/", StringComparison.OrdinalIgnoreCase);
        return redirect > 0 && (uri.Host == "release-assets.githubusercontent.com" || uri.Host == "objects.githubusercontent.com");
    }

    private string ReadText(Uri uri, RequestKind kind, int limit, int timeout)
    {
        using (var output = new MemoryStream())
        {
            Transfer(uri, kind, output, limit, timeout, false);
            return Encoding.UTF8.GetString(output.ToArray()).TrimStart('\uFEFF');
        }
    }

    private void CopyAsset(Uri uri, string path, int limit, int timeout, bool progress)
    {
        using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            Transfer(uri, RequestKind.Asset, output, limit, timeout, progress);
    }

    private void Transfer(Uri uri, RequestKind kind, Stream output, int limit, int timeout, bool progress)
    {
        var clock = Stopwatch.StartNew();
        for (int hop = 0; hop <= 4; hop++)
        {
            if (!Allowed(uri, kind, hop)) throw new UpdateError("拒绝不受信任的下载重定向");
            int remaining = timeout - (int)clock.ElapsedMilliseconds;
            if (remaining <= 0) throw new WebException("Timeout.", WebExceptionStatus.Timeout);
            var request = (HttpWebRequest)WebRequest.Create(uri);
            request.Proxy = fixture ? null : request.Proxy;
            request.AllowAutoRedirect = false;
            request.Timeout = remaining;
            request.ReadWriteTimeout = Math.Min(remaining, 5000);
            request.UserAgent = "TabletDisplay/" + AppVersion.Number;
            using (new Timer(_ => request.Abort(), null, remaining, Timeout.Infinite))
            using (var response = (HttpWebResponse)request.GetResponse())
            {
                int status = (int)response.StatusCode;
                if (status == 301 || status == 302 || status == 303 || status == 307 || status == 308)
                {
                    Uri target;
                    if (!Uri.TryCreate(uri, response.Headers["Location"], out target))
                        throw new UpdateError("下载重定向地址无效");
                    uri = target;
                    continue;
                }
                if (status != 200 || response.ContentLength > limit)
                    throw new UpdateError("发布文件响应无效或超过大小限制");
                long count = 0;
                if (progress) lock (gate) total = Math.Max(0, response.ContentLength);
                using (var body = response.GetResponseStream())
                {
                    var buffer = new byte[64 * 1024];
                    int length;
                    while ((length = body.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        count += length;
                        if (count > limit) throw new UpdateError("发布文件超过大小限制");
                        output.Write(buffer, 0, length);
                        if (progress) lock (gate) received = count;
                    }
                }
                if (response.ContentLength >= 0 && count != response.ContentLength)
                    throw new UpdateError("发布文件下载不完整");
                return;
            }
        }
        throw new UpdateError("下载重定向次数过多");
    }

    private static string ReadHash(string text, string name)
    {
        string hash = null;
        foreach (string line in text.Split('\n'))
        {
            var match = Regex.Match(line.Trim(), @"^([a-fA-F0-9]{64})[ \t]+\*?(.+)$");
            if (!match.Success || !string.Equals(match.Groups[2].Value, name, StringComparison.Ordinal)) continue;
            if (hash != null) throw new UpdateError("SHA256SUMS.txt 含有重复的安装包校验条目");
            hash = match.Groups[1].Value;
        }
        if (hash == null) throw new UpdateError("SHA256SUMS.txt 中缺少该安装包的校验条目");
        return hash;
    }

    private static bool VerifyPackage(Stream file, string path, string expected)
    {
        bool signed;
        using (var reader = new BinaryReader(file, Encoding.UTF8, true))
        {
            if (file.Length < 64) throw new UpdateError("安装包格式无效");
            file.Position = 0;
            if (reader.ReadUInt16() != 0x5a4d) throw new UpdateError("安装包格式无效");
            file.Position = 0x3c;
            int pe = reader.ReadInt32();
            if (pe < 64 || pe > file.Length - 26) throw new UpdateError("安装包格式无效");
            file.Position = pe;
            if (reader.ReadUInt32() != 0x4550)
                throw new UpdateError("安装包格式无效");
            ushort machine = reader.ReadUInt16();
            file.Position = (long)pe + 24;
            ushort magic = reader.ReadUInt16();
            bool managedAnyCpu = false;
            if (machine == 0x014c && magic == 0x10b)
            {
                try { managedAnyCpu = System.Reflection.AssemblyName.GetAssemblyName(path).ProcessorArchitecture ==
                    System.Reflection.ProcessorArchitecture.MSIL; }
                catch (BadImageFormatException) { }
            }
            if ((machine != 0x8664 || magic != 0x20b) && !managedAnyCpu)
                throw new UpdateError("安装包与 Windows x64 不兼容");
            const int coffHeader = 24;
            int securityDirectory = managedAnyCpu ? 128 : 144;
            file.Position = (long)pe + 20;
            int optionalSize = reader.ReadUInt16();
            long optionalStart = (long)pe + coffHeader;
            if (optionalSize < securityDirectory + 8 || optionalStart + optionalSize > file.Length)
                throw new UpdateError("安装包格式无效");
            file.Position = optionalStart + securityDirectory;
            uint certificateOffset = reader.ReadUInt32(), certificateSize = reader.ReadUInt32();
            signed = certificateOffset != 0 || certificateSize != 0;
        }
        string product = FileVersionInfo.GetVersionInfo(path).ProductVersion;
        Version embedded, expectedStable;
        bool valid = TryStableVersion(expected, out expectedStable)
            ? TryStableVersion(product, out embedded) && embedded == expectedStable
            : string.Equals(product, expected, StringComparison.Ordinal);
        if (!valid) throw new UpdateError("安装包版本与" + (expected.Contains("-beta.") ? "内测" : "正式") + "发布版本不一致");
        return signed;
    }

    private static void VerifySignature(string path, bool hasEmbeddedSignature)
    {
        var command = "$ProgressPreference='SilentlyContinue'; (Get-AuthenticodeSignature -LiteralPath '" + path.Replace("'", "''") + "').Status.ToString()";
        var info = PowerShellProcess.StartInfo(command);
        using (var process = Process.Start(info))
        {
            var output = process.StandardOutput.ReadToEndAsync();
            process.BeginErrorReadLine();
            if (!process.WaitForExit(20000))
            {
                process.Kill();
                throw new UpdateError("安装包签名校验超时");
            }
            string status = (output.Wait(1000) ? output.Result : "").Trim();
            if (process.ExitCode != 0 || status != "Valid" && (status != "NotSigned" || hasEmbeddedSignature))
                throw new UpdateError("安装包 Authenticode 签名无效，已取消安装");
        }
    }

    private static Process StartSetup(string path)
    {
        if (String.Equals(AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\'),
                @"D:\Projects\TabletDisplayLauncher", StringComparison.OrdinalIgnoreCase))
            throw new UpdateError("旧原型请退出控制台，用普通用户运行新版随附的 Update-Prototype.ps1，保留配对和服务。");
        return Process.Start(new ProcessStartInfo {
            FileName = path, Arguments = "--release-update", WorkingDirectory = Path.GetDirectoryName(path),
            UseShellExecute = true, Verb = "runas"
        });
    }

    public void Dispose()
    {
        Download old;
        lock (gate) { disposed = true; old = staged; staged = null; }
        if (old != null) old.Cleanup();
    }

    private void CleanExpiredDownloads()
    {
        // A successful upgrade closes the panel. Clean its staging files on a later launch.
        try
        {
            foreach (string path in Directory.EnumerateDirectories(tempRoot, DownloadPrefix + "*"))
            {
                Guid id;
                string name = Path.GetFileName(path);
                if (!name.StartsWith(DownloadPrefix, StringComparison.Ordinal) ||
                    !Guid.TryParseExact(name.Substring(DownloadPrefix.Length), "N", out id) ||
                    (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
                    Directory.GetLastWriteTimeUtc(path) > DateTime.UtcNow.AddDays(-1))
                    continue;
                foreach (string file in Directory.EnumerateFiles(path))
                {
                    string entry = Path.GetFileName(file);
                    if (entry == SumsName || PackageName.IsMatch(entry)) File.Delete(file);
                }
                if (!Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class Download
    {
        private readonly string directory;
        internal readonly string PackagePath, SumPath;
        internal string ExpectedHash;

        internal Download(string root, string name)
        {
            directory = Path.Combine(root, DownloadPrefix + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            PackagePath = Path.Combine(directory, name);
            SumPath = Path.Combine(directory, SumsName);
        }

        internal void Cleanup()
        {
            try { File.Delete(PackagePath); File.Delete(SumPath); Directory.Delete(directory); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class UpdateError : Exception
    {
        internal UpdateError(string message) : base(message) { }
    }

    private sealed class Release
    {
        internal Version Version;
        internal string Tag, Notes, PublishedAt, AndroidVersion;
        internal string Source, ManifestHash;
        internal bool IsBeta;
        internal Asset Package, Checksum;

        internal bool SameAssets(Release other)
        {
            return Tag == other.Tag && Package.name == other.Package.name &&
                Package.browser_download_url == other.Package.browser_download_url &&
                Checksum != null && other.Checksum != null &&
                Checksum.browser_download_url == other.Checksum.browser_download_url &&
                string.Equals(ManifestHash, other.ManifestHash, StringComparison.OrdinalIgnoreCase);
        }
    }

    private class BetaManifest
    {
        public int schemaVersion { get; set; }
        public string version { get; set; }
        public string notes { get; set; }
        public string publishedAt { get; set; }
    }

    private sealed class StableManifest : BetaManifest
    {
        public WindowsManifest windows { get; set; }
        public AndroidManifest android { get; set; }
    }

    private sealed class WindowsManifest
    {
        public string asset { get; set; }
        public string sha256 { get; set; }
    }

    private sealed class AndroidManifest
    {
        public string versionName { get; set; }
    }

    private sealed class ReleaseRow
    {
        public bool? draft { get; set; }
        public bool? prerelease { get; set; }
        public string tag_name { get; set; }
        public string body { get; set; }
        public string published_at { get; set; }
        public Asset[] assets { get; set; }
        internal string AndroidVersion, ManifestHash;
    }

    private sealed class Asset
    {
        public string name { get; set; }
        public string browser_download_url { get; set; }
    }
}
