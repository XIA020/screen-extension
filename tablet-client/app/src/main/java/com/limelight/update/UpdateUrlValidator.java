package com.limelight.update;

import java.net.URI;
import java.net.URISyntaxException;
import java.util.Locale;
import java.util.regex.Pattern;

/**
 * Strict URL and redirect whitelist validator for app update requests.
 * Pure Java (no Android or OkHttp runtime dependencies) for offline JVM testing.
 */
public final class UpdateUrlValidator {
    public static final String PRIMARY_MANIFEST_URL =
            "https://dl.xcbkyd.top/files/screen-extension/latest.json";
    public static final String GITHUB_RELEASES_API_URL =
            "https://api.github.com/repos/XIA020/screen-extension/releases?per_page=100";

    public static final String PRIMARY_HOST = "dl.xcbkyd.top";
    public static final String GITHUB_HOST = "github.com";
    public static final String GITHUB_API_HOST = "api.github.com";
    public static final String REDIRECT_HOST_OBJECTS = "objects.githubusercontent.com";
    public static final String REDIRECT_HOST_RELEASE_ASSETS = "release-assets.githubusercontent.com";

    public static final int MAX_REDIRECTS = 4;
    private static final int MAX_URL_LENGTH = 2048;

    public static final Pattern PRIMARY_APK_PATH_PATTERN = Pattern.compile(
            "^/files/screen-extension/v(?:0|[1-9][0-9]*)\\.(?:0|[1-9][0-9]*)\\.(?:0|[1-9][0-9]*)/TabletDisplay-Android-[0-9]+(?:\\.[0-9]+){1,2}\\.apk$");

    public static final Pattern GITHUB_APK_PATH_PATTERN = Pattern.compile(
            "^/XIA020/screen-extension/releases/download/v?(?:0|[1-9][0-9]*)\\.(?:0|[1-9][0-9]*)\\.(?:0|[1-9][0-9]*)/TabletDisplay-Android-(?:v)?[0-9]+(?:\\.[0-9]+){1,2}\\.apk$");

    public static final Pattern GITHUB_SHA256SUMS_PATH_PATTERN = Pattern.compile(
            "^/XIA020/screen-extension/releases/download/v?(?:0|[1-9][0-9]*)\\.(?:0|[1-9][0-9]*)\\.(?:0|[1-9][0-9]*)/SHA256SUMS\\.txt$");

    private UpdateUrlValidator() {
    }

    public static URI validateCommonHttps(String rawUrl) throws UpdateCatalogException {
        if (rawUrl == null || rawUrl.isEmpty() || rawUrl.length() > MAX_URL_LENGTH) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.SOURCE_REJECTED, "Empty or oversized URL");
        }
        for (int i = 0; i < rawUrl.length(); i++) {
            char c = rawUrl.charAt(i);
            if (c <= 0x20 || c >= 0x7F) {
                throw new UpdateCatalogException(UpdateCatalogException.Reason.SOURCE_REJECTED, "Illegal character in URL");
            }
        }

        final URI uri;
        try {
            uri = new URI(rawUrl);
        } catch (URISyntaxException e) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.SOURCE_REJECTED, "Malformed URL", e);
        }

        if (!uri.isAbsolute() || uri.isOpaque()) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.SOURCE_REJECTED, "URL must be absolute hierarchical HTTPS");
        }
        if (!"https".equalsIgnoreCase(uri.getScheme())) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.SOURCE_REJECTED, "Only HTTPS scheme is allowed");
        }
        if (uri.getRawUserInfo() != null) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.SOURCE_REJECTED, "URL userinfo is forbidden");
        }
        if (uri.getRawFragment() != null) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.SOURCE_REJECTED, "URL fragment is forbidden");
        }

        String host = uri.getHost();
        if (host == null || host.isEmpty()) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.SOURCE_REJECTED, "URL host is missing");
        }
        int port = uri.getPort();
        if (port != -1 && port != 443) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.SOURCE_REJECTED, "Only default HTTPS port 443 is allowed");
        }

        String rawAuthority = uri.getRawAuthority();
        if (rawAuthority == null
                || (!rawAuthority.equalsIgnoreCase(host) && !rawAuthority.equalsIgnoreCase(host + ":443"))) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.SOURCE_REJECTED, "Unexpected URL authority format");
        }

        String rawPath = uri.getRawPath();
        if (rawPath == null || !rawPath.startsWith("/")) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.SOURCE_REJECTED, "URL path is missing");
        }
        String lowerPath = rawPath.toLowerCase(Locale.US);
        if (lowerPath.contains("..")
                || lowerPath.contains("\\")
                || lowerPath.contains("//")
                || lowerPath.contains("%2e")
                || lowerPath.contains("%2f")
                || lowerPath.contains("%5c")
                || lowerPath.contains("%00")) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.SOURCE_REJECTED, "Unsafe URL path traversal or encoding");
        }
        return uri;
    }

    public static URI validatePrimaryManifestUrl(String url) throws UpdateCatalogException {
        URI uri = validateCommonHttps(url);
        if (!PRIMARY_HOST.equalsIgnoreCase(uri.getHost())) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.SOURCE_REJECTED, "Primary manifest host mismatch");
        }
        if (uri.getRawQuery() != null) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.SOURCE_REJECTED, "Primary manifest URL must not contain query");
        }
        if (!"/files/screen-extension/latest.json".equals(uri.getRawPath())) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.SOURCE_REJECTED, "Primary manifest path mismatch");
        }
        return uri;
    }

    public static URI validateGitHubApiUrl(String url) throws UpdateCatalogException {
        URI uri = validateCommonHttps(url);
        if (!GITHUB_API_HOST.equalsIgnoreCase(uri.getHost())) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.SOURCE_REJECTED, "GitHub API host mismatch");
        }
        if (!"/repos/XIA020/screen-extension/releases".equals(uri.getRawPath())) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.SOURCE_REJECTED, "GitHub API path mismatch");
        }
        if (!"per_page=100".equals(uri.getRawQuery())) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.SOURCE_REJECTED, "GitHub API query mismatch");
        }
        return uri;
    }

    public static URI validateApkDownloadUrl(String url, int hop) throws UpdateCatalogException {
        if (hop < 0 || hop > MAX_REDIRECTS) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.SOURCE_REJECTED, "Redirect hop limit exceeded");
        }
        URI uri = validateCommonHttps(url);
        String host = uri.getHost().toLowerCase(Locale.US);
        String rawPath = uri.getRawPath();

        if (hop == 0) {
            if (uri.getRawQuery() != null) {
                throw new UpdateCatalogException(UpdateCatalogException.Reason.SOURCE_REJECTED, "Initial asset URL must not contain query");
            }
            if (PRIMARY_HOST.equals(host)) {
                if (!PRIMARY_APK_PATH_PATTERN.matcher(rawPath).matches()) {
                    throw new UpdateCatalogException(UpdateCatalogException.Reason.SOURCE_REJECTED, "Primary APK path rejected");
                }
                return uri;
            }
            if (GITHUB_HOST.equals(host)) {
                if (!GITHUB_APK_PATH_PATTERN.matcher(rawPath).matches()) {
                    throw new UpdateCatalogException(UpdateCatalogException.Reason.SOURCE_REJECTED, "GitHub APK path rejected");
                }
                return uri;
            }
            throw new UpdateCatalogException(UpdateCatalogException.Reason.SOURCE_REJECTED, "Initial APK host rejected: " + host);
        }

        if (REDIRECT_HOST_OBJECTS.equals(host) || REDIRECT_HOST_RELEASE_ASSETS.equals(host)) {
            return uri;
        }
        throw new UpdateCatalogException(UpdateCatalogException.Reason.SOURCE_REJECTED, "Redirect host rejected: " + host);
    }

    public static URI validateSha256SumsUrl(String url, int hop) throws UpdateCatalogException {
        if (hop < 0 || hop > MAX_REDIRECTS) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.SOURCE_REJECTED, "Redirect hop limit exceeded");
        }
        URI uri = validateCommonHttps(url);
        String host = uri.getHost().toLowerCase(Locale.US);
        String rawPath = uri.getRawPath();

        if (hop == 0) {
            if (uri.getRawQuery() != null) {
                throw new UpdateCatalogException(UpdateCatalogException.Reason.SOURCE_REJECTED, "Initial SHA256SUMS URL must not contain query");
            }
            if (GITHUB_HOST.equals(host) && GITHUB_SHA256SUMS_PATH_PATTERN.matcher(rawPath).matches()) {
                return uri;
            }
            throw new UpdateCatalogException(UpdateCatalogException.Reason.SOURCE_REJECTED, "Initial SHA256SUMS URL rejected");
        }

        if (REDIRECT_HOST_OBJECTS.equals(host) || REDIRECT_HOST_RELEASE_ASSETS.equals(host)) {
            return uri;
        }
        throw new UpdateCatalogException(UpdateCatalogException.Reason.SOURCE_REJECTED, "Redirect host rejected: " + host);
    }

    public static String resolveRedirectUrl(String currentUrl, String locationHeader) throws UpdateCatalogException {
        if (locationHeader == null) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.SOURCE_REJECTED, "Missing Location header");
        }
        String trimmed = locationHeader.trim();
        if (trimmed.isEmpty() || trimmed.length() > MAX_URL_LENGTH) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.SOURCE_REJECTED, "Invalid Location header");
        }
        for (int i = 0; i < trimmed.length(); i++) {
            char c = trimmed.charAt(i);
            if (c <= 0x20 || c >= 0x7F) {
                throw new UpdateCatalogException(UpdateCatalogException.Reason.SOURCE_REJECTED, "Illegal character in Location header");
            }
        }
        try {
            URI base = new URI(currentUrl);
            URI resolved = base.resolve(trimmed);
            return resolved.toASCIIString();
        } catch (URISyntaxException | IllegalArgumentException e) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.SOURCE_REJECTED, "Failed to resolve redirect Location", e);
        }
    }
}
