package com.limelight.update;

/**
 * Offline pure-JVM unit test suite for Android in-app update protocol parsing,
 * security validation, fallback selection, SHA256SUMS.txt lookup, version comparison,
 * URL/redirect whitelisting, notes sanitization, and cache cleanup rules.
 */
public final class AppUpdateTest {
    private static final String VALID_SHA_A =
            "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private static final String VALID_SHA_B =
            "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";

    private static int passed = 0;

    private static void check(boolean condition, String label) {
        if (!condition) {
            throw new AssertionError("FAIL: " + label);
        }
        passed++;
        System.out.println("PASS " + label);
    }

    private interface ThrowingRunnable {
        void run() throws Exception;
    }

    private static void checkThrowsCatalog(ThrowingRunnable action, String label) {
        try {
            action.run();
        } catch (UpdateCatalogException expected) {
            passed++;
            System.out.println("PASS " + label);
            return;
        } catch (Exception other) {
            throw new AssertionError("FAIL (unexpected " + other.getClass().getSimpleName() + "): " + label, other);
        }
        throw new AssertionError("FAIL (did not throw): " + label);
    }

    public static void testPrimaryManifestValidAndVersionComparison() throws Exception {
        String json = "{"
                + "\"schemaVersion\": 1,"
                + "\"version\": \"v0.4.4\","
                + "\"publishedAt\": \"2026-12-20T08:30:00Z\","
                + "\"notes\": \"<p>修复若干问题</p><script>evil()</script><li>新增自动更新</li>\","
                + "\"windows\": {\"asset\": \"TabletDisplay-Setup.exe\", \"sha256\": \"" + VALID_SHA_B + "\"},"
                + "\"android\": {"
                + "  \"versionName\": \"12.14\","
                + "  \"versionCode\": 327,"
                + "  \"asset\": \"TabletDisplay-Android-12.14.apk\","
                + "  \"sha256\": \"" + VALID_SHA_A.toUpperCase() + "\","
                + "  \"url\": \"https://evil.example/hijack.apk\""
                + "}"
                + "}";

        UpdateInfo info = UpdateCatalogParser.parsePrimaryManifest(json, "12.13", 326);
        check(info != null, "primary manifest returns update when versionCode > current");
        check(UpdateInfo.SOURCE_PRIMARY.equals(info.source), "primary source tag matches");
        check("v0.4.4".equals(info.releaseVersion), "primary releaseVersion parsed");
        check("12.14".equals(info.versionName) && info.versionCode == 327, "primary versionName and versionCode parsed");
        check("https://dl.xcbkyd.top/files/screen-extension/v0.4.4/TabletDisplay-Android-12.14.apk"
                .equals(info.downloadUrl), "primary download URL strictly constructed (ignores injected url)");
        check(VALID_SHA_A.equals(info.sha256), "primary sha256 normalized to lowercase");
        check("2026-12-20".equals(info.getDisplayDate()), "displayDate extracts YYYY-MM-DD");
        check(!info.notes.contains("<script>") && !info.notes.contains("evil()")
                && info.notes.contains("修复若干问题") && info.notes.contains("新增自动更新"),
                "primary notes sanitized cleanly");

        // Equal versionCode => no update (returns null, does not throw)
        UpdateInfo same = UpdateCatalogParser.parsePrimaryManifest(json, "12.14", 327);
        check(same == null, "equal versionCode returns null (up to date)");

        // Lower versionCode => no update
        UpdateInfo lower = UpdateCatalogParser.parsePrimaryManifest(json, "12.15", 328);
        check(lower == null, "lower versionCode returns null");

        // Omitted versionCode => falls back to semantic versionName comparison
        String noCodeJson = "{"
                + "\"schemaVersion\": 1,"
                + "\"version\": \"v0.4.4\","
                + "\"android\": {"
                + "  \"versionName\": \"12.13.1\","
                + "  \"asset\": \"TabletDisplay-Android-12.13.1.apk\","
                + "  \"sha256\": \"" + VALID_SHA_A + "\""
                + "}"
                + "}";
        UpdateInfo semverUpdate = UpdateCatalogParser.parsePrimaryManifest(noCodeJson, "12.13", 326);
        check(semverUpdate != null && "12.13.1".equals(semverUpdate.versionName) && semverUpdate.versionCode == 0,
                "omitted versionCode falls back to semver 12.13.1 > 12.13");
        UpdateInfo semverSame = UpdateCatalogParser.parsePrimaryManifest(noCodeJson, "12.13.1", 326);
        check(semverSame == null, "omitted versionCode equal semver returns null");
    }

    public static void testPrimaryManifestRejectsInvalidAndUnsafePayloads() {
        String badSchema2 = "{\"schemaVersion\":2,\"version\":\"v0.4.4\",\"android\":{\"versionName\":\"12.14\",\"versionCode\":327,\"asset\":\"TabletDisplay-Android-12.14.apk\",\"sha256\":\"" + VALID_SHA_A + "\"}}";
        checkThrowsCatalog(() -> UpdateCatalogParser.parsePrimaryManifest(badSchema2, "12.13", 326),
                "reject unsupported schemaVersion=2");

        String stringSchema = "{\"schemaVersion\":\"1\",\"version\":\"v0.4.4\",\"android\":{\"versionName\":\"12.14\",\"versionCode\":327,\"asset\":\"TabletDisplay-Android-12.14.apk\",\"sha256\":\"" + VALID_SHA_A + "\"}}";
        checkThrowsCatalog(() -> UpdateCatalogParser.parsePrimaryManifest(stringSchema, "12.13", 326),
                "reject string schemaVersion=\"1\"");

        String floatSchema = "{\"schemaVersion\":1.0,\"version\":\"v0.4.4\",\"android\":{\"versionName\":\"12.14\",\"versionCode\":327,\"asset\":\"TabletDisplay-Android-12.14.apk\",\"sha256\":\"" + VALID_SHA_A + "\"}}";
        checkThrowsCatalog(() -> UpdateCatalogParser.parsePrimaryManifest(floatSchema, "12.13", 326),
                "reject float schemaVersion=1.0");

        String betaVersion = "{\"schemaVersion\":1,\"version\":\"v0.4.4-beta.1\",\"android\":{\"versionName\":\"12.14\",\"versionCode\":327,\"asset\":\"TabletDisplay-Android-12.14.apk\",\"sha256\":\"" + VALID_SHA_A + "\"}}";
        checkThrowsCatalog(() -> UpdateCatalogParser.parsePrimaryManifest(betaVersion, "12.13", 326),
                "reject prerelease/beta version in latest.json");

        String traversalVersion = "{\"schemaVersion\":1,\"version\":\"v0.4.4/../evil\",\"android\":{\"versionName\":\"12.14\",\"versionCode\":327,\"asset\":\"TabletDisplay-Android-12.14.apk\",\"sha256\":\"" + VALID_SHA_A + "\"}}";
        checkThrowsCatalog(() -> UpdateCatalogParser.parsePrimaryManifest(traversalVersion, "12.13", 326),
                "reject path traversal in version");

        String traversalAsset = "{\"schemaVersion\":1,\"version\":\"v0.4.4\",\"android\":{\"versionName\":\"12.14\",\"versionCode\":327,\"asset\":\"../TabletDisplay-Android-12.14.apk\",\"sha256\":\"" + VALID_SHA_A + "\"}}";
        checkThrowsCatalog(() -> UpdateCatalogParser.parsePrimaryManifest(traversalAsset, "12.13", 326),
                "reject path traversal in android.asset");

        String slashAsset = "{\"schemaVersion\":1,\"version\":\"v0.4.4\",\"android\":{\"versionName\":\"12.14\",\"versionCode\":327,\"asset\":\"sub/TabletDisplay-Android-12.14.apk\",\"sha256\":\"" + VALID_SHA_A + "\"}}";
        checkThrowsCatalog(() -> UpdateCatalogParser.parsePrimaryManifest(slashAsset, "12.13", 326),
                "reject slash in android.asset");

        String badSha = "{\"schemaVersion\":1,\"version\":\"v0.4.4\",\"android\":{\"versionName\":\"12.14\",\"versionCode\":327,\"asset\":\"TabletDisplay-Android-12.14.apk\",\"sha256\":\"1234\"}}";
        checkThrowsCatalog(() -> UpdateCatalogParser.parsePrimaryManifest(badSha, "12.13", 326),
                "reject short/invalid sha256");

        String truncated = "{\"schemaVersion\":1,\"version\":\"v0.4.4\"";
        checkThrowsCatalog(() -> UpdateCatalogParser.parsePrimaryManifest(truncated, "12.13", 326),
                "reject truncated JSON");

        String negCode = "{\"schemaVersion\":1,\"version\":\"v0.4.4\",\"android\":{\"versionName\":\"12.14\",\"versionCode\":-1,\"asset\":\"TabletDisplay-Android-12.14.apk\",\"sha256\":\"" + VALID_SHA_A + "\"}}";
        checkThrowsCatalog(() -> UpdateCatalogParser.parsePrimaryManifest(negCode, "12.13", 326),
                "reject negative versionCode");

        String betaName = "{\"schemaVersion\":1,\"version\":\"v0.4.4\",\"android\":{\"versionName\":\"12.14-beta.1\",\"versionCode\":327,\"asset\":\"TabletDisplay-Android-12.14.apk\",\"sha256\":\"" + VALID_SHA_A + "\"}}";
        checkThrowsCatalog(() -> UpdateCatalogParser.parsePrimaryManifest(betaName, "12.13", 326),
                "reject non-stable android.versionName");

        String missingAndroid = "{\"schemaVersion\":1,\"version\":\"v0.4.4\"}";
        checkThrowsCatalog(() -> UpdateCatalogParser.parsePrimaryManifest(missingAndroid, "12.13", 326),
                "reject missing android object");

        checkThrowsCatalog(() -> UpdateCatalogParser.parseGitHubReleases("{\"not\":\"array\"}", "12.13"),
                "reject non-array GitHub releases JSON");
    }

    public static void testGitHubReleasesFallback() throws Exception {
        String ghJson = "["
                // 1. Draft release (must skip even though version 99.0)
                + "{\"tag_name\":\"v9.0.0\",\"draft\":true,\"prerelease\":false,\"assets\":["
                + "{\"name\":\"TabletDisplay-Android-99.0.apk\",\"browser_download_url\":\"https://github.com/XIA020/screen-extension/releases/download/v9.0.0/TabletDisplay-Android-99.0.apk\"},"
                + "{\"name\":\"SHA256SUMS.txt\",\"browser_download_url\":\"https://github.com/XIA020/screen-extension/releases/download/v9.0.0/SHA256SUMS.txt\"}"
                + "]},"
                // 2. Prerelease (must skip)
                + "{\"tag_name\":\"v0.5.0\",\"draft\":false,\"prerelease\":true,\"assets\":["
                + "{\"name\":\"TabletDisplay-Android-13.0.apk\",\"browser_download_url\":\"https://github.com/XIA020/screen-extension/releases/download/v0.5.0/TabletDisplay-Android-13.0.apk\"},"
                + "{\"name\":\"SHA256SUMS.txt\",\"browser_download_url\":\"https://github.com/XIA020/screen-extension/releases/download/v0.5.0/SHA256SUMS.txt\"}"
                + "]},"
                // 3. Beta tag_name with prerelease=false (must skip)
                + "{\"tag_name\":\"v0.5.0-beta.1\",\"draft\":false,\"prerelease\":false,\"assets\":["
                + "{\"name\":\"TabletDisplay-Android-13.1.apk\",\"browser_download_url\":\"https://github.com/XIA020/screen-extension/releases/download/v0.5.0-beta.1/TabletDisplay-Android-13.1.apk\"},"
                + "{\"name\":\"SHA256SUMS.txt\",\"browser_download_url\":\"https://github.com/XIA020/screen-extension/releases/download/v0.5.0-beta.1/SHA256SUMS.txt\"}"
                + "]},"
                // 4. Duplicate APK assets in one release (must skip)
                + "{\"tag_name\":\"v0.4.9\",\"draft\":false,\"prerelease\":false,\"assets\":["
                + "{\"name\":\"TabletDisplay-Android-12.19.apk\",\"browser_download_url\":\"https://github.com/XIA020/screen-extension/releases/download/v0.4.9/TabletDisplay-Android-12.19.apk\"},"
                + "{\"name\":\"TabletDisplay-Android-12.18.apk\",\"browser_download_url\":\"https://github.com/XIA020/screen-extension/releases/download/v0.4.9/TabletDisplay-Android-12.18.apk\"},"
                + "{\"name\":\"SHA256SUMS.txt\",\"browser_download_url\":\"https://github.com/XIA020/screen-extension/releases/download/v0.4.9/SHA256SUMS.txt\"}"
                + "]},"
                // 5. Missing SHA256SUMS.txt (must skip)
                + "{\"tag_name\":\"v0.4.8\",\"draft\":false,\"prerelease\":false,\"assets\":["
                + "{\"name\":\"TabletDisplay-Android-12.18.apk\",\"browser_download_url\":\"https://github.com/XIA020/screen-extension/releases/download/v0.4.8/TabletDisplay-Android-12.18.apk\"}"
                + "]},"
                // 6. Evil asset host (must skip)
                + "{\"tag_name\":\"v0.4.7\",\"draft\":false,\"prerelease\":false,\"assets\":["
                + "{\"name\":\"TabletDisplay-Android-12.17.apk\",\"browser_download_url\":\"https://evil.example/XIA020/screen-extension/releases/download/v0.4.7/TabletDisplay-Android-12.17.apk\"},"
                + "{\"name\":\"SHA256SUMS.txt\",\"browser_download_url\":\"https://github.com/XIA020/screen-extension/releases/download/v0.4.7/SHA256SUMS.txt\"}"
                + "]},"
                // 7. Valid older release 12.14
                + "{\"tag_name\":\"v0.4.4\",\"draft\":false,\"prerelease\":false,\"published_at\":\"2026-12-16T00:00:00Z\",\"body\":\"Older note\",\"assets\":["
                + "{\"name\":\"TabletDisplay-Android-12.14.apk\",\"browser_download_url\":\"https://github.com/XIA020/screen-extension/releases/download/v0.4.4/TabletDisplay-Android-12.14.apk\"},"
                + "{\"name\":\"SHA256SUMS.txt\",\"browser_download_url\":\"https://github.com/XIA020/screen-extension/releases/download/v0.4.4/SHA256SUMS.txt\"}"
                + "]},"
                // 8. Valid highest release 12.15 with optional 'v' in asset name
                + "{\"tag_name\":\"v0.4.5\",\"draft\":false,\"prerelease\":false,\"published_at\":\"2026-12-18T12:00:00Z\",\"body\":\"<b>备源更新说明</b>\",\"assets\":["
                + "{\"name\":\"TabletDisplay-Android-v12.15.apk\",\"browser_download_url\":\"https://github.com/XIA020/screen-extension/releases/download/v0.4.5/TabletDisplay-Android-v12.15.apk\"},"
                + "{\"name\":\"SHA256SUMS.txt\",\"browser_download_url\":\"https://github.com/XIA020/screen-extension/releases/download/v0.4.5/SHA256SUMS.txt\"}"
                + "]}"
                + "]";

        UpdateInfo info = UpdateCatalogParser.parseGitHubReleases(ghJson, "12.13");
        check(info != null, "GitHub fallback finds highest valid stable release");
        check(UpdateInfo.SOURCE_GITHUB.equals(info.source), "GitHub source tag matches");
        check("12.15".equals(info.versionName) && "v0.4.5".equals(info.releaseVersion),
                "GitHub fallback picks 12.15 over 12.14 and skips drafts/prereleases/invalid");
        check("TabletDisplay-Android-v12.15.apk".equals(info.assetName),
                "GitHub fallback keeps exact remote assetName for SHA256SUMS lookup");
        check("TabletDisplay-Android-12.15.apk".equals(info.localFileName),
                "GitHub fallback normalizes localFileName for UpdateApkProvider");
        check(info.sha256 == null && info.sha256SumsUrl != null,
                "GitHub fallback stores SHA256SUMS.txt URL for pre-download verification");
        check("备源更新说明".equals(info.notes), "GitHub body notes sanitized");

        // When already on 12.15, returns null
        check(UpdateCatalogParser.parseGitHubReleases(ghJson, "12.15") == null,
                "GitHub fallback returns null when already at latest version");
    }

    public static void testSha256SumsParsing() throws Exception {
        String validSums = "\uFEFF# release checksums\r\n"
                + VALID_SHA_B + "  TabletDisplay-Setup.exe\r\n"
                + VALID_SHA_A.toUpperCase() + " *./TabletDisplay-Android-12.14.apk\r\n";

        String hash = UpdateCatalogParser.parseSha256Sums(validSums, "TabletDisplay-Android-12.14.apk");
        check(VALID_SHA_A.equals(hash), "SHA256SUMS parses BOM + asterisk + ./ prefix and lowercases hash");

        String missingSums = VALID_SHA_B + "  TabletDisplay-Setup.exe\n";
        checkThrowsCatalog(() -> UpdateCatalogParser.parseSha256Sums(missingSums, "TabletDisplay-Android-12.14.apk"),
                "SHA256SUMS rejects missing entry");

        String duplicateSums = VALID_SHA_A + "  TabletDisplay-Android-12.14.apk\n"
                + VALID_SHA_B + "  TabletDisplay-Android-12.14.apk\n";
        checkThrowsCatalog(() -> UpdateCatalogParser.parseSha256Sums(duplicateSums, "TabletDisplay-Android-12.14.apk"),
                "SHA256SUMS rejects duplicate conflicting entries");

        String identicalDuplicateSums = VALID_SHA_A + "  TabletDisplay-Android-12.14.apk\n"
                + VALID_SHA_A + "  TabletDisplay-Android-12.14.apk\n";
        checkThrowsCatalog(() -> UpdateCatalogParser.parseSha256Sums(identicalDuplicateSums, "TabletDisplay-Android-12.14.apk"),
                "SHA256SUMS rejects duplicate identical entries");

        checkThrowsCatalog(() -> UpdateCatalogParser.parseSha256Sums(validSums, "../TabletDisplay-Android-12.14.apk"),
                "SHA256SUMS rejects unsafe expected asset name");
    }

    public static void testUrlWhitelistAndRedirects() throws Exception {
        // Primary hop 0 allowed
        UpdateUrlValidator.validateApkDownloadUrl(
                "https://dl.xcbkyd.top/files/screen-extension/v0.4.3/TabletDisplay-Android-12.13.apk", 0);
        check(true, "allow valid dl.xcbkyd.top APK URL at hop 0");

        // Primary hop 0 with :443 allowed
        UpdateUrlValidator.validateApkDownloadUrl(
                "https://dl.xcbkyd.top:443/files/screen-extension/v0.4.3/TabletDisplay-Android-12.13.1.apk", 0);
        check(true, "allow explicit :443 on valid dl.xcbkyd.top APK URL");

        // Primary rejections
        checkThrowsCatalog(() -> UpdateUrlValidator.validateApkDownloadUrl(
                "http://dl.xcbkyd.top/files/screen-extension/v0.4.3/TabletDisplay-Android-12.13.apk", 0),
                "reject HTTP scheme");
        checkThrowsCatalog(() -> UpdateUrlValidator.validateApkDownloadUrl(
                "https://dl.xcbkyd.top:8443/files/screen-extension/v0.4.3/TabletDisplay-Android-12.13.apk", 0),
                "reject non-443 port");
        checkThrowsCatalog(() -> UpdateUrlValidator.validateApkDownloadUrl(
                "https://user:pass@dl.xcbkyd.top/files/screen-extension/v0.4.3/TabletDisplay-Android-12.13.apk", 0),
                "reject URL userinfo");
        checkThrowsCatalog(() -> UpdateUrlValidator.validateApkDownloadUrl(
                "https://dl.xcbkyd.top/files/screen-extension/v0.4.3/TabletDisplay-Android-12.13.apk#frag", 0),
                "reject URL fragment");
        checkThrowsCatalog(() -> UpdateUrlValidator.validateApkDownloadUrl(
                "https://dl.xcbkyd.top/files/screen-extension/v0.4.3/TabletDisplay-Android-12.13.apk?token=1", 0),
                "reject query on dl.xcbkyd.top APK URL");
        checkThrowsCatalog(() -> UpdateUrlValidator.validateApkDownloadUrl(
                "https://dl.xcbkyd.top/files/screen-extension/v0.4.3/TabletDisplay-Android-12.13.apk", 1),
                "reject dl.xcbkyd.top at hop > 0");
        checkThrowsCatalog(() -> UpdateUrlValidator.validateApkDownloadUrl(
                "https://dl.xcbkyd.top/files/screen-extension/v0.4.3/%2e%2e/TabletDisplay-Android-12.13.apk", 0),
                "reject encoded path traversal");

        // GitHub hop 0 & CDN redirect hops 1..4
        UpdateUrlValidator.validateApkDownloadUrl(
                "https://github.com/XIA020/screen-extension/releases/download/v0.4.4/TabletDisplay-Android-12.14.apk", 0);
        check(true, "allow valid github.com release download URL at hop 0");

        UpdateUrlValidator.validateApkDownloadUrl(
                "https://objects.githubusercontent.com/github-production-release-asset-123/asset?sig=abc", 1);
        check(true, "allow objects.githubusercontent.com with query at hop 1");

        UpdateUrlValidator.validateApkDownloadUrl(
                "https://release-assets.githubusercontent.com/github-production-release-asset-123/asset?sig=abc", 4);
        check(true, "allow release-assets.githubusercontent.com at hop 4");

        checkThrowsCatalog(() -> UpdateUrlValidator.validateApkDownloadUrl(
                "https://objects.githubusercontent.com/asset?sig=abc", 0),
                "reject objects.githubusercontent.com at hop 0");
        checkThrowsCatalog(() -> UpdateUrlValidator.validateApkDownloadUrl(
                "https://objects.githubusercontent.com/asset?sig=abc", 5),
                "reject redirect at hop 5 (> MAX_REDIRECTS=4)");
        checkThrowsCatalog(() -> UpdateUrlValidator.validateApkDownloadUrl(
                "https://github.com/other/repo/releases/download/v0.4.4/TabletDisplay-Android-12.14.apk", 0),
                "reject foreign GitHub repo download path");
        checkThrowsCatalog(() -> UpdateUrlValidator.validateApkDownloadUrl(
                "https://evil.example/TabletDisplay-Android-12.14.apk", 1),
                "reject untrusted redirect host");

        // SHA256SUMS URL validation
        UpdateUrlValidator.validateSha256SumsUrl(
                "https://github.com/XIA020/screen-extension/releases/download/v0.4.4/SHA256SUMS.txt", 0);
        UpdateUrlValidator.validateSha256SumsUrl(
                "https://objects.githubusercontent.com/sums?sig=xyz", 1);
        check(true, "allow valid GitHub SHA256SUMS.txt URL and CDN redirect");
        checkThrowsCatalog(() -> UpdateUrlValidator.validateSha256SumsUrl(
                "https://dl.xcbkyd.top/files/screen-extension/v0.4.4/SHA256SUMS.txt", 0),
                "reject non-GitHub host for SHA256SUMS.txt");

        // Primary manifest & GitHub API URLs + redirect resolution
        UpdateUrlValidator.validatePrimaryManifestUrl(UpdateUrlValidator.PRIMARY_MANIFEST_URL);
        UpdateUrlValidator.validateGitHubApiUrl(UpdateUrlValidator.GITHUB_RELEASES_API_URL);
        check(true, "allow official primary manifest and GitHub API URLs");
        checkThrowsCatalog(() -> UpdateUrlValidator.validatePrimaryManifestUrl(
                "https://dl.xcbkyd.top/files/screen-extension/latest.json?v=1"),
                "reject primary manifest URL with query");
        String resolved = UpdateUrlValidator.resolveRedirectUrl(
                "https://github.com/XIA020/screen-extension/releases/download/v0.4.4/TabletDisplay-Android-12.14.apk",
                "https://objects.githubusercontent.com/release/123?sig=ok");
        check("https://objects.githubusercontent.com/release/123?sig=ok".equals(resolved),
                "resolveRedirectUrl returns valid absolute CDN URL");
        checkThrowsCatalog(() -> UpdateUrlValidator.resolveRedirectUrl(
                "https://github.com/XIA020/screen-extension/releases/download/v0.4.4/TabletDisplay-Android-12.14.apk",
                "https://objects.githubusercontent.com/bad\r\nHeader: x"),
                "resolveRedirectUrl rejects CRLF injection");
    }

    public static void testVersionIgnoreNotesAndCacheCleanup() throws Exception {
        check(UpdateCatalogParser.compareVersions("12.10", "12.9") > 0, "semver 12.10 > 12.9");
        check(UpdateCatalogParser.compareVersions("12.13.0", "12.13") == 0, "semver 12.13.0 == 12.13");
        check(UpdateCatalogParser.compareVersions("12.13.1", "12.13") > 0, "semver 12.13.1 > 12.13");

        UpdateInfo v14 = new UpdateInfo(UpdateInfo.SOURCE_PRIMARY, "v0.4.4", "12.14", 327,
                "TabletDisplay-Android-12.14.apk", "https://dl.xcbkyd.top/files/screen-extension/v0.4.4/TabletDisplay-Android-12.14.apk",
                VALID_SHA_A, null, "", "");
        UpdateInfo v15 = new UpdateInfo(UpdateInfo.SOURCE_PRIMARY, "v0.4.5", "12.15", 328,
                "TabletDisplay-Android-12.15.apk", "https://dl.xcbkyd.top/files/screen-extension/v0.4.5/TabletDisplay-Android-12.15.apk",
                VALID_SHA_A, null, "", "");
        check(UpdateCatalogParser.isVersionIgnored(v14, "12.14", 327), "ignored version 12.14 stays ignored");
        check(!UpdateCatalogParser.isVersionIgnored(v15, "12.14", 327), "newer version 12.15 bypasses ignore");

        // Notes sanitization: control chars, bidi override, HTML, truncation > 1600
        StringBuilder huge = new StringBuilder();
        huge.append("<style>body{}</style>Hello\u0000\u0007\u202E<br>World\r\n\r\n\r\n");
        for (int i = 0; i < 2000; i++) {
            huge.append('A');
        }
        String sanitized = UpdateCatalogParser.sanitizeNotes(huge.toString());
        check(sanitized.length() == UpdateCatalogParser.MAX_NOTES_LENGTH && sanitized.endsWith("…"),
                "long notes truncated to exact 1600 chars with ellipsis");
        check(!sanitized.contains("\u0000") && !sanitized.contains("\u202E") && !sanitized.contains("<style>"),
                "control chars, bidi overrides, and style tags removed");
        check(sanitized.startsWith("Hello\nWorld\n\nA"), "line breaks preserved and excess blank lines collapsed");

        check("AB\nC\uD83D\uDE00".equals(UpdateCatalogParser.sanitizeNotes(
                "A\u0085\u200B\u061C\u202E\uDB40\uDC01B\nC\uD83D\uDE00")),
                "Unicode control and format code points removed while newline and emoji survive");

        // Cache cleanup retention
        long now = 1_765_000_000_000L;
        long recent = now - 60_000L;
        long expired = now - UpdateCatalogParser.CACHE_MAX_AGE_MS - 1_000L;
        check(UpdateCatalogParser.shouldDeleteCachedFile("TabletDisplay-Android-12.14.apk.part", recent, now, "12.13"),
                "cache cleanup deletes leftover .part");
        check(UpdateCatalogParser.shouldDeleteCachedFile("TabletDisplay-Android-12.14.apk", expired, now, "12.13"),
                "cache cleanup deletes APK older than 24h");
        check(UpdateCatalogParser.shouldDeleteCachedFile("TabletDisplay-Android-12.13.apk", recent, now, "12.13"),
                "cache cleanup deletes already-installed version APK");
        check(UpdateCatalogParser.shouldDeleteCachedFile("TabletDisplay-Android-12.12.apk", recent, now, "12.13"),
                "cache cleanup deletes older version APK");
        check(!UpdateCatalogParser.shouldDeleteCachedFile("TabletDisplay-Android-12.14.apk", recent, now, "12.13"),
                "cache cleanup retains fresh newer APK");
        check(UpdateCatalogParser.shouldDeleteCachedFile("unexpected.tmp", recent, now, "12.13"),
                "cache cleanup deletes unexpected filename");
    }

    public static void main(String[] args) throws Exception {
        testPrimaryManifestValidAndVersionComparison();
        testPrimaryManifestRejectsInvalidAndUnsafePayloads();
        testGitHubReleasesFallback();
        testSha256SumsParsing();
        testUrlWhitelistAndRedirects();
        testVersionIgnoreNotesAndCacheCleanup();
        System.out.println("ANDROID_UPDATE_TESTS_TOTAL " + passed + " PASS");
    }
}
