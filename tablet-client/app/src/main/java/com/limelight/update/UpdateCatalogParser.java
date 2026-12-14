package com.limelight.update;

import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

import java.util.Locale;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

/**
 * Pure-logic parser and validator for primary latest.json, GitHub Releases fallback,
 * SHA256SUMS.txt checksum lookup, semantic version comparison, notes sanitization,
 * and update cache retention rules.
 */
public final class UpdateCatalogParser {
    public static final int SUPPORTED_SCHEMA_VERSION = 1;
    public static final int MAX_NOTES_LENGTH = 1600;
    public static final long CACHE_MAX_AGE_MS = 24L * 60L * 60L * 1000L;

    public static final Pattern PRIMARY_VERSION_PATTERN =
            Pattern.compile("^v(?:0|[1-9][0-9]*)\\.(?:0|[1-9][0-9]*)\\.(?:0|[1-9][0-9]*)$");
    public static final Pattern GITHUB_TAG_PATTERN =
            Pattern.compile("^v?(?:0|[1-9][0-9]*)\\.(?:0|[1-9][0-9]*)\\.(?:0|[1-9][0-9]*)$");
    public static final Pattern PRIMARY_APK_ASSET_PATTERN =
            Pattern.compile("^TabletDisplay-Android-([0-9]+(?:\\.[0-9]+){1,2})\\.apk$");
    public static final Pattern GITHUB_APK_ASSET_PATTERN =
            Pattern.compile("^TabletDisplay-Android-(?:v)?([0-9]+(?:\\.[0-9]+){1,2})\\.apk$");
    public static final Pattern NUMERIC_VERSION_PATTERN =
            Pattern.compile("^[0-9]+(?:\\.[0-9]+){1,2}$");
    public static final Pattern SHA256_HEX_PATTERN =
            Pattern.compile("^[0-9a-fA-F]{64}$");

    private static final Pattern SHA256_LINE_PATTERN =
            Pattern.compile("^([0-9a-fA-F]{64})[ \\t]+\\*?(?:\\./)?(.+)$");
    private static final Pattern SCRIPT_BLOCK_PATTERN =
            Pattern.compile("(?is)<script\\b[^>]*>.*?</script>");
    private static final Pattern STYLE_BLOCK_PATTERN =
            Pattern.compile("(?is)<style\\b[^>]*>.*?</style>");
    private static final Pattern LINE_BREAK_TAG_PATTERN =
            Pattern.compile("(?i)<(?:br\\s*/?|/p|/div|/li|/h[1-6])\\s*>");
    private static final Pattern HTML_TAG_PATTERN =
            Pattern.compile("<[^>]+>");
    private static final Pattern EXCESS_NEWLINES_PATTERN =
            Pattern.compile("\\n{3,}");

    private UpdateCatalogParser() {
    }

    /**
     * Parses primary latest.json.
     *
     * @return UpdateInfo if a newer version is available, or null if already up to date.
     * @throws UpdateCatalogException if the JSON payload is invalid or fails security checks.
     */
    public static UpdateInfo parsePrimaryManifest(String jsonText,
                                                  String currentVersionName,
                                                  int currentVersionCode) throws UpdateCatalogException {
        if (jsonText == null || jsonText.trim().isEmpty()) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.INVALID_CATALOG, "Empty primary manifest");
        }
        final JSONObject root;
        try {
            root = new JSONObject(jsonText);
        } catch (JSONException e) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.INVALID_CATALOG, "Malformed primary manifest JSON", e);
        }

        int schemaVersion = requireStrictInt(root, "schemaVersion");
        if (schemaVersion != SUPPORTED_SCHEMA_VERSION) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.INVALID_CATALOG,
                    "Unsupported schemaVersion: " + schemaVersion);
        }

        String releaseVersion = requireStrictString(root, "version");
        if (!PRIMARY_VERSION_PATTERN.matcher(releaseVersion).matches()) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.INVALID_CATALOG,
                    "Invalid or non-stable release version: " + releaseVersion);
        }

        JSONObject androidObj = requireStrictObject(root, "android");
        String assetName = requireStrictString(androidObj, "asset");
        Matcher assetMatcher = PRIMARY_APK_ASSET_PATTERN.matcher(assetName);
        if (!assetMatcher.matches()) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.INVALID_CATALOG,
                    "Invalid Android asset file name: " + assetName);
        }
        String assetVersion = assetMatcher.group(1);

        String versionName;
        if (androidObj.has("versionName") && !androidObj.isNull("versionName")) {
            versionName = requireStrictString(androidObj, "versionName");
            if (!NUMERIC_VERSION_PATTERN.matcher(versionName).matches()) {
                throw new UpdateCatalogException(UpdateCatalogException.Reason.INVALID_CATALOG,
                        "Invalid Android versionName: " + versionName);
            }
        } else {
            versionName = assetVersion;
        }

        int versionCode = optStrictNonNegativeInt(androidObj, "versionCode", 0);

        String sha256Raw = requireStrictString(androidObj, "sha256");
        if (!SHA256_HEX_PATTERN.matcher(sha256Raw).matches()) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.INVALID_CATALOG,
                    "Invalid Android SHA-256");
        }
        String sha256 = sha256Raw.toLowerCase(Locale.US);

        // Strictly build download URL from validated releaseVersion and assetName; never trust arbitrary URLs.
        String downloadUrl = "https://" + UpdateUrlValidator.PRIMARY_HOST
                + "/files/screen-extension/" + releaseVersion + "/" + assetName;
        UpdateUrlValidator.validateApkDownloadUrl(downloadUrl, 0);

        if (!isUpdateAvailable(versionName, versionCode, currentVersionName, currentVersionCode)) {
            return null;
        }

        String publishedAt = sanitizeSingleLine(optLenientString(root, "publishedAt"), 64);
        String notes = sanitizeNotes(optLenientString(root, "notes"));

        return new UpdateInfo(
                UpdateInfo.SOURCE_PRIMARY,
                releaseVersion,
                versionName,
                versionCode,
                assetName,
                downloadUrl,
                sha256,
                null,
                publishedAt,
                notes);
    }

    /**
     * Parses GitHub Releases API JSON array and returns the highest valid stable Android APK
     * strictly newer than currentVersionName, or null if none is newer.
     */
    public static UpdateInfo parseGitHubReleases(String jsonText,
                                                 String currentVersionName) throws UpdateCatalogException {
        if (jsonText == null || jsonText.trim().isEmpty()) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.INVALID_CATALOG, "Empty GitHub releases payload");
        }
        final JSONArray releases;
        try {
            releases = new JSONArray(jsonText);
        } catch (JSONException e) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.INVALID_CATALOG, "Malformed GitHub releases JSON", e);
        }

        UpdateInfo best = null;
        for (int i = 0; i < releases.length(); i++) {
            JSONObject release = releases.optJSONObject(i);
            if (release == null) {
                continue;
            }
            if (!isStrictFalse(release, "draft") || !isStrictFalse(release, "prerelease")) {
                continue;
            }
            String tagName = optStrictStringOrNull(release, "tag_name");
            if (tagName == null || !GITHUB_TAG_PATTERN.matcher(tagName).matches()) {
                continue;
            }

            JSONArray assets = release.optJSONArray("assets");
            if (assets == null) {
                continue;
            }

            String matchedApkName = null;
            String matchedApkVersion = null;
            String matchedApkUrl = null;
            int apkCount = 0;

            String matchedSumsUrl = null;
            int sumsCount = 0;

            for (int j = 0; j < assets.length(); j++) {
                JSONObject asset = assets.optJSONObject(j);
                if (asset == null) {
                    continue;
                }
                String name = optStrictStringOrNull(asset, "name");
                String url = optStrictStringOrNull(asset, "browser_download_url");
                if (name == null || url == null) {
                    continue;
                }
                Matcher apkMatcher = GITHUB_APK_ASSET_PATTERN.matcher(name);
                if (apkMatcher.matches()) {
                    apkCount++;
                    matchedApkName = name;
                    matchedApkVersion = apkMatcher.group(1);
                    matchedApkUrl = url;
                } else if ("SHA256SUMS.txt".equals(name)) {
                    sumsCount++;
                    matchedSumsUrl = url;
                }
            }

            if (apkCount != 1 || sumsCount != 1) {
                continue;
            }

            try {
                UpdateUrlValidator.validateApkDownloadUrl(matchedApkUrl, 0);
                UpdateUrlValidator.validateSha256SumsUrl(matchedSumsUrl, 0);
            } catch (UpdateCatalogException ignored) {
                continue;
            }

            if (compareVersions(matchedApkVersion, currentVersionName) <= 0) {
                continue;
            }

            String publishedAt = sanitizeSingleLine(optLenientString(release, "published_at"), 64);
            String notes = sanitizeNotes(optLenientString(release, "body"));
            UpdateInfo candidate = new UpdateInfo(
                    UpdateInfo.SOURCE_GITHUB,
                    tagName,
                    matchedApkVersion,
                    0,
                    matchedApkName,
                    matchedApkUrl,
                    null,
                    matchedSumsUrl,
                    publishedAt,
                    notes);

            if (best == null || isHigherGitHubCandidate(candidate, best)) {
                best = candidate;
            }
        }

        return best;
    }

    private static boolean isHigherGitHubCandidate(UpdateInfo candidate, UpdateInfo currentBest)
            throws UpdateCatalogException {
        int verCmp = compareVersions(candidate.versionName, currentBest.versionName);
        if (verCmp != 0) {
            return verCmp > 0;
        }
        return compareVersions(candidate.releaseVersion, currentBest.releaseVersion) > 0;
    }

    /**
     * Parses SHA256SUMS.txt and returns the unique 64-char lowercase hex SHA-256 for expectedAssetName.
     * Rejects missing or duplicate entries.
     */
    public static String parseSha256Sums(String content, String expectedAssetName) throws UpdateCatalogException {
        if (expectedAssetName == null || !GITHUB_APK_ASSET_PATTERN.matcher(expectedAssetName).matches()) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.CHECKSUM_MISSING, "Invalid expected asset name");
        }
        if (content == null || content.trim().isEmpty()) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.CHECKSUM_MISSING, "Empty SHA256SUMS.txt");
        }

        String normalized = content;
        if (!normalized.isEmpty() && normalized.charAt(0) == '\uFEFF') {
            normalized = normalized.substring(1);
        }

        String matchedHash = null;
        int matchCount = 0;

        String[] lines = normalized.split("\\r?\\n");
        for (String rawLine : lines) {
            String line = rawLine.trim();
            if (line.isEmpty() || line.startsWith("#")) {
                continue;
            }
            Matcher m = SHA256_LINE_PATTERN.matcher(line);
            if (!m.matches()) {
                continue;
            }
            String hash = m.group(1);
            String fileName = m.group(2).trim();
            if (expectedAssetName.equals(fileName)) {
                matchCount++;
                matchedHash = hash.toLowerCase(Locale.US);
            }
        }

        if (matchCount == 0) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.CHECKSUM_MISSING,
                    "No SHA-256 entry found for " + expectedAssetName);
        }
        if (matchCount > 1) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.CHECKSUM_MISSING,
                    "Duplicate SHA-256 entries found for " + expectedAssetName);
        }
        return matchedHash;
    }

    public static boolean isUpdateAvailable(String candidateVersionName,
                                            int candidateVersionCode,
                                            String currentVersionName,
                                            int currentVersionCode) throws UpdateCatalogException {
        if (candidateVersionCode > 0) {
            return candidateVersionCode > currentVersionCode;
        }
        return compareVersions(candidateVersionName, currentVersionName) > 0;
    }

    public static boolean isVersionIgnored(UpdateInfo candidate,
                                           String ignoredVersionName,
                                           int ignoredVersionCode) {
        if (candidate == null) {
            return false;
        }
        if (candidate.versionCode > 0 && ignoredVersionCode > 0) {
            return candidate.versionCode <= ignoredVersionCode;
        }
        if (ignoredVersionName == null || ignoredVersionName.isEmpty()) {
            return false;
        }
        try {
            return compareVersions(candidate.versionName, ignoredVersionName) <= 0;
        } catch (UpdateCatalogException e) {
            return false;
        }
    }

    /**
     * Compares two numeric dotted versions (optional leading 'v'/'V').
     * Returns > 0 if v1 > v2, < 0 if v1 < v2, 0 if equal.
     */
    public static int compareVersions(String v1, String v2) throws UpdateCatalogException {
        int[] p1 = parseVersionParts(v1);
        int[] p2 = parseVersionParts(v2);
        int maxLen = Math.max(p1.length, p2.length);
        for (int i = 0; i < maxLen; i++) {
            int a = i < p1.length ? p1[i] : 0;
            int b = i < p2.length ? p2[i] : 0;
            if (a != b) {
                return a < b ? -1 : 1;
            }
        }
        return 0;
    }

    private static int[] parseVersionParts(String raw) throws UpdateCatalogException {
        if (raw == null) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.INVALID_CATALOG, "Null version");
        }
        String s = raw.trim();
        if (s.startsWith("v") || s.startsWith("V")) {
            s = s.substring(1);
        }
        if (!NUMERIC_VERSION_PATTERN.matcher(s).matches()) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.INVALID_CATALOG, "Invalid version format: " + raw);
        }
        String[] segments = s.split("\\.");
        int[] nums = new int[segments.length];
        for (int i = 0; i < segments.length; i++) {
            try {
                nums[i] = Integer.parseInt(segments[i]);
            } catch (NumberFormatException e) {
                throw new UpdateCatalogException(UpdateCatalogException.Reason.INVALID_CATALOG, "Version number overflow: " + raw, e);
            }
        }
        return nums;
    }

    /**
     * Sanitizes release notes into plain text: strips script/style blocks and HTML tags,
     * removes control and bidi override characters, normalizes line endings, and truncates to 1600 chars.
     */
    public static String sanitizeNotes(String raw) {
        if (raw == null || raw.isEmpty()) {
            return "";
        }
        String text = raw.replace("\r\n", "\n").replace('\r', '\n');
        text = SCRIPT_BLOCK_PATTERN.matcher(text).replaceAll("");
        text = STYLE_BLOCK_PATTERN.matcher(text).replaceAll("");
        text = LINE_BREAK_TAG_PATTERN.matcher(text).replaceAll("\n");
        text = HTML_TAG_PATTERN.matcher(text).replaceAll("");

        StringBuilder sb = new StringBuilder(Math.min(text.length(), MAX_NOTES_LENGTH));
        for (int i = 0; i < text.length(); i++) {
            char c = text.charAt(i);
            if (c == '\t') {
                sb.append(' ');
            } else if (c == '\n') {
                sb.append('\n');
            } else if (c < 0x20 || c == 0x7F
                    || (c >= 0x202A && c <= 0x202E)
                    || (c >= 0x2066 && c <= 0x2069)) {
                // strip control and bidi override chars
            } else {
                sb.append(c);
            }
        }

        String cleaned = EXCESS_NEWLINES_PATTERN.matcher(sb.toString()).replaceAll("\n\n").trim();
        if (cleaned.length() > MAX_NOTES_LENGTH) {
            return cleaned.substring(0, MAX_NOTES_LENGTH - 1) + "…";
        }
        return cleaned;
    }

    private static String sanitizeSingleLine(String raw, int maxLen) {
        if (raw == null || raw.isEmpty()) {
            return "";
        }
        StringBuilder sb = new StringBuilder();
        for (int i = 0; i < raw.length(); i++) {
            char c = raw.charAt(i);
            if (c >= 0x20 && c != 0x7F && !(c >= 0x202A && c <= 0x202E) && !(c >= 0x2066 && c <= 0x2069)) {
                sb.append(c);
                if (sb.length() >= maxLen) {
                    break;
                }
            }
        }
        return sb.toString().trim();
    }

    /**
     * Determines whether a cached file in cacheDir/updates should be purged on startup.
     */
    public static boolean shouldDeleteCachedFile(String fileName,
                                                 long lastModifiedMs,
                                                 long nowMs,
                                                 String installedVersionName) {
        if (fileName == null || fileName.isEmpty()) {
            return true;
        }
        if (fileName.endsWith(".part")) {
            return true;
        }
        Matcher m = PRIMARY_APK_ASSET_PATTERN.matcher(fileName);
        if (!m.matches()) {
            return true;
        }
        if (nowMs - lastModifiedMs > CACHE_MAX_AGE_MS) {
            return true;
        }
        String fileVersion = m.group(1);
        try {
            return compareVersions(fileVersion, installedVersionName) <= 0;
        } catch (UpdateCatalogException e) {
            return true;
        }
    }

    private static int requireStrictInt(JSONObject obj, String key) throws UpdateCatalogException {
        if (!obj.has(key) || obj.isNull(key)) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.INVALID_CATALOG, "Missing integer field: " + key);
        }
        Object val = obj.opt(key);
        if (val instanceof Integer) {
            return (Integer) val;
        }
        if (val instanceof Long) {
            long l = (Long) val;
            if (l >= Integer.MIN_VALUE && l <= Integer.MAX_VALUE) {
                return (int) l;
            }
        }
        throw new UpdateCatalogException(UpdateCatalogException.Reason.INVALID_CATALOG, "Field is not an integer: " + key);
    }

    private static int optStrictNonNegativeInt(JSONObject obj, String key, int defaultValue)
            throws UpdateCatalogException {
        if (!obj.has(key) || obj.isNull(key)) {
            return defaultValue;
        }
        int val = requireStrictInt(obj, key);
        if (val < 0) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.INVALID_CATALOG, "Negative integer field: " + key);
        }
        return val;
    }

    private static String requireStrictString(JSONObject obj, String key) throws UpdateCatalogException {
        String s = optStrictStringOrNull(obj, key);
        if (s == null || s.isEmpty()) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.INVALID_CATALOG, "Missing string field: " + key);
        }
        return s;
    }

    private static String optStrictStringOrNull(JSONObject obj, String key) {
        if (!obj.has(key) || obj.isNull(key)) {
            return null;
        }
        Object val = obj.opt(key);
        return (val instanceof String) ? (String) val : null;
    }

    private static String optLenientString(JSONObject obj, String key) {
        String s = optStrictStringOrNull(obj, key);
        return s != null ? s : "";
    }

    private static JSONObject requireStrictObject(JSONObject obj, String key) throws UpdateCatalogException {
        if (!obj.has(key) || obj.isNull(key)) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.INVALID_CATALOG, "Missing object field: " + key);
        }
        Object val = obj.opt(key);
        if (val instanceof JSONObject) {
            return (JSONObject) val;
        }
        throw new UpdateCatalogException(UpdateCatalogException.Reason.INVALID_CATALOG, "Field is not a JSON object: " + key);
    }

    private static boolean isStrictFalse(JSONObject obj, String key) {
        if (!obj.has(key) || obj.isNull(key)) {
            return false;
        }
        Object val = obj.opt(key);
        return (val instanceof Boolean) && !((Boolean) val);
    }
}
