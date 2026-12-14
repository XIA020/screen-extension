package com.limelight.update;

/**
 * Immutable metadata for a validated Android app update candidate.
 */
public final class UpdateInfo {
    public static final String SOURCE_PRIMARY = "dl.xcbkyd.top";
    public static final String SOURCE_GITHUB = "github";

    public final String source;
    public final String releaseVersion;
    public final String versionName;
    public final int versionCode;
    public final String assetName;
    public final String localFileName;
    public final String downloadUrl;
    public final String sha256;
    public final String sha256SumsUrl;
    public final String publishedAt;
    public final String notes;

    public UpdateInfo(String source,
                      String releaseVersion,
                      String versionName,
                      int versionCode,
                      String assetName,
                      String downloadUrl,
                      String sha256,
                      String sha256SumsUrl,
                      String publishedAt,
                      String notes) {
        this.source = source != null ? source : "";
        this.releaseVersion = releaseVersion != null ? releaseVersion : "";
        this.versionName = versionName != null ? versionName : "";
        this.versionCode = Math.max(0, versionCode);
        this.assetName = assetName != null ? assetName : "";
        this.localFileName = "TabletDisplay-Android-" + this.versionName + ".apk";
        this.downloadUrl = downloadUrl != null ? downloadUrl : "";
        this.sha256 = sha256;
        this.sha256SumsUrl = sha256SumsUrl;
        this.publishedAt = publishedAt != null ? publishedAt : "";
        this.notes = notes != null ? notes : "";
    }

    public String getDisplayDate() {
        if (publishedAt.length() >= 10
                && Character.isDigit(publishedAt.charAt(0))
                && Character.isDigit(publishedAt.charAt(1))
                && Character.isDigit(publishedAt.charAt(2))
                && Character.isDigit(publishedAt.charAt(3))
                && publishedAt.charAt(4) == '-'
                && Character.isDigit(publishedAt.charAt(5))
                && Character.isDigit(publishedAt.charAt(6))
                && publishedAt.charAt(7) == '-'
                && Character.isDigit(publishedAt.charAt(8))
                && Character.isDigit(publishedAt.charAt(9))) {
            return publishedAt.substring(0, 10);
        }
        return publishedAt;
    }
}
