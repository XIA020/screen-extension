package com.limelight.update;

import android.app.Activity;
import android.app.AlertDialog;
import android.content.ActivityNotFoundException;
import android.content.Context;
import android.content.Intent;
import android.content.SharedPreferences;
import android.net.Uri;
import android.os.Build;
import android.os.Handler;
import android.os.Looper;
import android.provider.Settings;
import android.view.LayoutInflater;
import android.view.View;
import android.widget.ProgressBar;
import android.widget.ScrollView;
import android.widget.TextView;
import android.widget.Toast;

import com.limelight.BuildConfig;
import com.limelight.LimeLog;
import com.limelight.R;
import com.limelight.UpdateApkProvider;

import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.lang.ref.WeakReference;
import java.net.SocketTimeoutException;
import java.nio.charset.Charset;
import java.security.MessageDigest;
import java.security.NoSuchAlgorithmException;
import java.util.Collections;
import java.util.HashMap;
import java.util.Locale;
import java.util.Map;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicBoolean;

import okhttp3.Call;
import okhttp3.HttpUrl;
import okhttp3.OkHttpClient;
import okhttp3.Request;
import okhttp3.Response;
import okhttp3.ResponseBody;

/**
 * Coordinates in-app update checking (primary dl.xcbkyd.top manifest + silent GitHub fallback),
 * strict redirect-whitelisted APK download, mandatory SHA-256 verification, cache cleanup,
 * unknown-sources permission flow, and native AlertDialog presentation.
 */
public final class AppUpdateManager {
    private static final String PREFS_NAME = "tablet_display_update";
    private static final String KEY_LAST_AUTO_CHECK_MS = "last_auto_check_ms";
    private static final String KEY_IGNORED_VERSION_NAME = "ignored_version_name";
    private static final String KEY_IGNORED_VERSION_CODE = "ignored_version_code";

    private static final long AUTO_CHECK_INTERVAL_MS = 12L * 60L * 60L * 1000L;
    private static final int MAX_PRIMARY_MANIFEST_BYTES = 32 * 1024;
    private static final int MAX_GITHUB_RELEASES_BYTES = 2 * 1024 * 1024;
    private static final int MAX_SHA256SUMS_BYTES = 64 * 1024;
    private static final long MAX_APK_BYTES = 128L * 1024L * 1024L;
    private static final long PROGRESS_THROTTLE_MS = 100L;
    private static final Charset UTF_8 = Charset.forName("UTF-8");
    private static final Charset US_ASCII = Charset.forName("US-ASCII");

    private static final AppUpdateManager INSTANCE = new AppUpdateManager();

    public interface ForegroundCheck {
        boolean canPresentAutoDialog();
    }

    private interface UrlHopValidator {
        void validate(String url, int hop) throws UpdateCatalogException;
    }

    private interface DownloadProgressListener {
        void onFetchingChecksum();
        void onDownloadProgress(long downloadedBytes, long totalBytes);
        void onVerifying();
    }

    private static final class VerifiedApk {
        final File file;
        final String sha256;

        VerifiedApk(File file, String sha256) {
            this.file = file;
            this.sha256 = sha256;
        }
    }

    private static final class DownloadCancelledException extends IOException {
        DownloadCancelledException() {
            super("Download cancelled by user");
        }
    }

    private final Handler mainHandler = new Handler(Looper.getMainLooper());
    private final OkHttpClient primaryClient;
    private final OkHttpClient githubClient;
    private final OkHttpClient downloadClient;

    private final AtomicBoolean checkInProgress = new AtomicBoolean(false);
    private final AtomicBoolean downloadInProgress = new AtomicBoolean(false);
    private volatile AtomicBoolean activeDownloadCancel;

    private volatile boolean sessionDeferred = false;
    private volatile Call activeCheckCall = null;
    private volatile Call activeDownloadCall = null;

    private WeakReference<Activity> pendingInstallOwner;
    private volatile File pendingInstallFile = null;
    private volatile String pendingInstallSha256 = null;
    private volatile boolean waitingForInstallPermission = false;

    private AlertDialog activeDialog = null;
    private WeakReference<Activity> activeDialogOwner = null;

    private AppUpdateManager() {
        OkHttpClient base = new OkHttpClient.Builder()
                .followRedirects(false)
                .followSslRedirects(false)
                .build();
        this.primaryClient = base.newBuilder()
                .connectTimeout(4000, TimeUnit.MILLISECONDS)
                .readTimeout(4000, TimeUnit.MILLISECONDS)
                .writeTimeout(4000, TimeUnit.MILLISECONDS)
                .callTimeout(4500, TimeUnit.MILLISECONDS)
                .build();
        this.githubClient = base.newBuilder()
                .connectTimeout(6000, TimeUnit.MILLISECONDS)
                .readTimeout(6000, TimeUnit.MILLISECONDS)
                .writeTimeout(6000, TimeUnit.MILLISECONDS)
                .callTimeout(7000, TimeUnit.MILLISECONDS)
                .build();
        this.downloadClient = base.newBuilder()
                .connectTimeout(10000, TimeUnit.MILLISECONDS)
                .readTimeout(20000, TimeUnit.MILLISECONDS)
                .writeTimeout(10000, TimeUnit.MILLISECONDS)
                .build();
    }

    public static AppUpdateManager getInstance() {
        return INSTANCE;
    }

    /**
     * Removes stale (> 24h), installed/older, unknown, or leftover .part files from cacheDir/updates.
     */
    public void cleanupCacheAsync(Context context) {
        if (context == null || downloadInProgress.get()) {
            return;
        }
        final Context appContext = context.getApplicationContext();
        new Thread(() -> {
            if (downloadInProgress.get()) {
                return;
            }
            File dir = UpdateApkProvider.getUpdatesDir(appContext);
            if (!dir.isDirectory()) {
                return;
            }
            File[] files = dir.listFiles();
            if (files == null) {
                return;
            }
            long now = System.currentTimeMillis();
            for (File file : files) {
                if (downloadInProgress.get()) {
                    return;
                }
                if (file.isFile() && UpdateCatalogParser.shouldDeleteCachedFile(
                        file.getName(), file.lastModified(), now, BuildConfig.VERSION_NAME)) {
                    if (!file.delete()) {
                        LimeLog.warning("AppUpdate: failed to delete stale cache file " + file.getName());
                    }
                }
            }
        }, "update-cache-cleanup").start();
    }

    /**
     * Low-frequency silent automatic update check on PcView startup (non-debug builds only, max once per 12h).
     */
    public void checkSilentlyIfDue(Activity activity, ForegroundCheck foregroundCheck) {
        if (activity == null || !isOfficialBuild() || sessionDeferred) {
            return;
        }
        if (downloadInProgress.get()) {
            return;
        }
        Context appContext = activity.getApplicationContext();
        SharedPreferences prefs = appContext.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE);
        long now = System.currentTimeMillis();
        long lastCheck = prefs.getLong(KEY_LAST_AUTO_CHECK_MS, 0L);
        if (lastCheck > 0 && now >= lastCheck && (now - lastCheck) < AUTO_CHECK_INTERVAL_MS) {
            return;
        }
        if (!checkInProgress.compareAndSet(false, true)) {
            return;
        }
        prefs.edit().putLong(KEY_LAST_AUTO_CHECK_MS, now).apply();
        final WeakReference<Activity> activityRef = new WeakReference<>(activity);

        new Thread(() -> {
            UpdateInfo info = null;
            try {
                info = fetchUpdateBlocking(null);
            } catch (Exception e) {
                LimeLog.info("AppUpdate: silent check failed: " + e.getClass().getSimpleName());
            } finally {
                activeCheckCall = null;
            }

            String ignoredName = prefs.getString(KEY_IGNORED_VERSION_NAME, "");
            int ignoredCode = prefs.getInt(KEY_IGNORED_VERSION_CODE, 0);
            final UpdateInfo found = info;
            mainHandler.post(() -> {
                try {
                    Activity host = activityRef.get();
                    if (found != null && !sessionDeferred && !downloadInProgress.get()
                            && canPresent(host, foregroundCheck)
                            && !UpdateCatalogParser.isVersionIgnored(found, ignoredName, ignoredCode)) {
                        showUpdateAvailableDialog(host, found, foregroundCheck);
                    }
                } finally {
                    checkInProgress.set(false);
                }
            });
        }, "update-auto-check").start();
    }

    /**
     * Interactive manual check triggered by user tap on version badge or settings item.
     */
    public void checkManually(Activity activity) {
        checkManually(activity, () -> hasUpdateWindowFocus(activity));
    }

    public void checkManually(Activity activity, ForegroundCheck foregroundCheck) {
        if (!canPresent(activity, foregroundCheck)) {
            return;
        }
        if (downloadInProgress.get()) {
            Toast.makeText(activity, R.string.update_status_preparing, Toast.LENGTH_SHORT).show();
            return;
        }
        if (!checkInProgress.compareAndSet(false, true)) {
            Toast.makeText(activity, R.string.update_checking_message, Toast.LENGTH_SHORT).show();
            return;
        }

        final AtomicBoolean manualCancelled = new AtomicBoolean(false);
        final WeakReference<Activity> activityRef = new WeakReference<>(activity);

        AlertDialog checkingDialog = new AlertDialog.Builder(activity)
                .setTitle(R.string.update_checking_title)
                .setMessage(R.string.update_checking_message)
                .setNegativeButton(R.string.update_action_cancel, (d, which) -> {
                    manualCancelled.set(true);
                    Call c = activeCheckCall;
                    if (c != null) {
                        c.cancel();
                    }
                })
                .setOnCancelListener(d -> {
                    manualCancelled.set(true);
                    Call c = activeCheckCall;
                    if (c != null) {
                        c.cancel();
                    }
                })
                .create();
        showManagedDialog(activity, checkingDialog);

        new Thread(() -> {
            UpdateInfo info = null;
            Exception error = null;
            try {
                info = fetchUpdateBlocking(manualCancelled);
            } catch (Exception e) {
                error = e;
            } finally {
                activeCheckCall = null;
            }

            final UpdateInfo found = info;
            final Exception failure = error;
            mainHandler.post(() -> {
                Activity host = activityRef.get();
                boolean canShow = canPresent(host, foregroundCheck);
                dismissOwnedDialog(checkingDialog);
                checkInProgress.set(false);
                if (manualCancelled.get()) {
                    return;
                }
                if (!canShow) {
                    return;
                }
                if (failure != null) {
                    showCheckFailedDialog(host, describeError(host, failure), foregroundCheck);
                } else if (found == null) {
                    Toast.makeText(host,
                            host.getString(R.string.update_already_latest, BuildConfig.VERSION_NAME),
                            Toast.LENGTH_SHORT).show();
                } else {
                    showUpdateAvailableDialog(host, found, foregroundCheck);
                }
            });
        }, "update-manual-check").start();
    }

    /**
     * Called from PcView.onResume() and StreamSettings.onResume() to continue pending installation
     * once the user grants unknown-app-sources permission on Android 8.0+.
     */
    public void onActivityResume(Activity activity) {
        onActivityResume(activity, () -> hasUpdateWindowFocus(activity));
    }

    public void onActivityResume(Activity activity, ForegroundCheck foregroundCheck) {
        if (!isActivityUsable(activity) || !isOfficialBuild()) {
            return;
        }
        if (!waitingForInstallPermission || pendingInstallFile == null || pendingInstallSha256 == null
                || pendingInstallOwner == null || pendingInstallOwner.get() != activity) {
            return;
        }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O
                && !activity.getPackageManager().canRequestPackageInstalls()) {
            return;
        }

        final File apkFile = pendingInstallFile;
        final String expectedSha256 = pendingInstallSha256;
        waitingForInstallPermission = false;
        pendingInstallFile = null;
        pendingInstallSha256 = null;

        final WeakReference<Activity> activityRef = new WeakReference<>(activity);
        new Thread(() -> {
            boolean valid = false;
            try {
                if (apkFile.isFile() && apkFile.length() > 0 && apkFile.length() <= MAX_APK_BYTES) {
                    String actual = computeFileSha256(apkFile);
                    valid = constantTimeEquals(actual, expectedSha256);
                }
            } catch (IOException e) {
                LimeLog.warning("AppUpdate: failed to re-verify pending APK: " + e.getMessage());
            }
            final boolean ok = valid;
            mainHandler.post(() -> {
                Activity host = activityRef.get();
                if (!canPresent(host, foregroundCheck)) {
                    return;
                }
                if (ok) {
                    launchSystemInstaller(host, apkFile);
                } else {
                    Toast.makeText(host, R.string.update_error_checksum_mismatch, Toast.LENGTH_LONG).show();
                }
            });
        }, "update-resume-verify").start();
    }

    public void onActivityDestroy(Activity activity) {
        if (activity == null) {
            return;
        }
        Activity owner = activeDialogOwner != null ? activeDialogOwner.get() : null;
        if (owner == activity) {
            dismissManagedDialog();
        }
    }

    private UpdateInfo fetchUpdateBlocking(AtomicBoolean cancelled) throws IOException, UpdateCatalogException {
        if (cancelled != null && cancelled.get()) {
            throw new DownloadCancelledException();
        }
        try {
            String manifestJson = fetchTextWithWhitelist(
                    primaryClient,
                    UpdateUrlValidator.PRIMARY_MANIFEST_URL,
                    (url, hop) -> UpdateUrlValidator.validatePrimaryManifestUrl(url),
                    false,
                    MAX_PRIMARY_MANIFEST_BYTES,
                    Collections.singletonMap("Accept", "application/json"),
                    null);
            return UpdateCatalogParser.parsePrimaryManifest(
                    manifestJson, BuildConfig.VERSION_NAME, BuildConfig.VERSION_CODE);
        } catch (Exception primaryError) {
            if (cancelled != null && cancelled.get()) {
                throw new DownloadCancelledException();
            }
            LimeLog.warning("AppUpdate: primary manifest unavailable ("
                    + primaryError.getClass().getSimpleName() + "), falling back to GitHub Releases");
        }

        if (cancelled != null && cancelled.get()) {
            throw new DownloadCancelledException();
        }
        Map<String, String> ghHeaders = new HashMap<>();
        ghHeaders.put("Accept", "application/vnd.github+json");
        ghHeaders.put("X-GitHub-Api-Version", "2022-11-28");
        String releasesJson = fetchTextWithWhitelist(
                githubClient,
                UpdateUrlValidator.GITHUB_RELEASES_API_URL,
                (url, hop) -> UpdateUrlValidator.validateGitHubApiUrl(url),
                false,
                MAX_GITHUB_RELEASES_BYTES,
                ghHeaders,
                null);
        return UpdateCatalogParser.parseGitHubReleases(releasesJson, BuildConfig.VERSION_NAME);
    }

    private void showUpdateAvailableDialog(Activity activity, UpdateInfo info, ForegroundCheck foregroundCheck) {
        if (!isActivityUsable(activity)) {
            return;
        }

        StringBuilder msg = new StringBuilder();
        msg.append(activity.getString(R.string.update_version_transition,
                BuildConfig.VERSION_NAME, info.versionName));
        if (!info.releaseVersion.isEmpty()) {
            msg.append('\n').append(activity.getString(R.string.update_release_tag, info.releaseVersion));
        }
        String displayDate = info.getDisplayDate();
        if (!displayDate.isEmpty()) {
            msg.append('\n').append(activity.getString(R.string.update_published_at, displayDate));
        }
        if (!info.notes.isEmpty()) {
            msg.append("\n\n").append(activity.getString(R.string.update_notes_header))
                    .append('\n').append(info.notes);
        }
        if (!isOfficialBuild()) {
            msg.append("\n\n").append(activity.getString(R.string.update_debug_notice));
        }

        float density = activity.getResources().getDisplayMetrics().density;
        int hPad = (int) (24 * density + 0.5f);
        int vPad = (int) (14 * density + 0.5f);

        TextView textView = new TextView(activity);
        textView.setText(msg.toString());
        textView.setTextSize(14f);
        textView.setPadding(hPad, vPad, hPad, vPad);

        ScrollView scrollView = new ScrollView(activity);
        scrollView.addView(textView);

        AlertDialog dialog = new AlertDialog.Builder(activity)
                .setTitle(activity.getString(R.string.update_available_title, info.versionName))
                .setView(scrollView)
                .setPositiveButton(R.string.update_action_now, (d, which) -> {
                    if (!canPresent(activity, foregroundCheck)) {
                        return;
                    }
                    if (!isOfficialBuild()) {
                        showDebugBlockedDialog(activity);
                    } else {
                        startDownloadFlow(activity, info, foregroundCheck);
                    }
                })
                .setNeutralButton(R.string.update_action_ignore, (d, which) -> {
                    SharedPreferences prefs = activity.getApplicationContext()
                            .getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE);
                    prefs.edit()
                            .putString(KEY_IGNORED_VERSION_NAME, info.versionName)
                            .putInt(KEY_IGNORED_VERSION_CODE, info.versionCode)
                            .apply();
                })
                .setNegativeButton(R.string.update_action_later, (d, which) -> sessionDeferred = true)
                .create();
        showManagedDialog(activity, dialog);
    }

    private void showDebugBlockedDialog(Activity activity) {
        if (!isActivityUsable(activity)) {
            return;
        }
        AlertDialog dialog = new AlertDialog.Builder(activity)
                .setTitle(R.string.title_check_for_updates)
                .setMessage(R.string.update_debug_blocked_message)
                .setPositiveButton(android.R.string.ok, null)
                .create();
        showManagedDialog(activity, dialog);
    }

    private void startDownloadFlow(Activity activity, UpdateInfo info, ForegroundCheck foregroundCheck) {
        if (!canPresent(activity, foregroundCheck) || !isOfficialBuild() || checkInProgress.get()) {
            return;
        }
        if (!downloadInProgress.compareAndSet(false, true)) {
            return;
        }
        AtomicBoolean cancelled = new AtomicBoolean(false);
        activeDownloadCancel = cancelled;

        View content = LayoutInflater.from(activity).inflate(R.layout.dialog_update_progress, null);
        TextView statusView = content.findViewById(R.id.updateProgressStatus);
        ProgressBar progressBar = content.findViewById(R.id.updateProgressBar);
        statusView.setText(R.string.update_status_preparing);
        progressBar.setIndeterminate(true);

        final WeakReference<Activity> activityRef = new WeakReference<>(activity);

        AlertDialog progressDialog = new AlertDialog.Builder(activity)
                .setTitle(activity.getString(R.string.update_downloading_title, info.versionName))
                .setView(content)
                .setCancelable(false)
                .setNegativeButton(R.string.update_action_cancel, null)
                .create();
        progressDialog.setCanceledOnTouchOutside(false);
        showManagedDialog(activity, progressDialog);
        progressDialog.getButton(AlertDialog.BUTTON_NEGATIVE).setOnClickListener(v -> {
            cancelActiveDownload(cancelled);
            dismissOwnedDialog(progressDialog);
        });

        final Context appContext = activity.getApplicationContext();
        final DownloadProgressListener listener = new DownloadProgressListener() {
            @Override
            public void onFetchingChecksum() {
                mainHandler.post(() -> {
                    statusView.setText(R.string.update_status_fetching_checksum);
                    progressBar.setIndeterminate(true);
                });
            }

            @Override
            public void onDownloadProgress(long downloadedBytes, long totalBytes) {
                mainHandler.post(() -> {
                    if (totalBytes > 0) {
                        int percent = (int) Math.min(100L, (downloadedBytes * 100L) / totalBytes);
                        progressBar.setIndeterminate(false);
                        progressBar.setProgress(percent);
                        statusView.setText(appContext.getString(
                                R.string.update_status_downloading_known,
                                formatBytes(downloadedBytes),
                                formatBytes(totalBytes),
                                percent));
                    } else {
                        progressBar.setIndeterminate(true);
                        statusView.setText(appContext.getString(
                                R.string.update_status_downloading_unknown,
                                formatBytes(downloadedBytes)));
                    }
                });
            }

            @Override
            public void onVerifying() {
                mainHandler.post(() -> {
                    progressBar.setIndeterminate(true);
                    statusView.setText(R.string.update_status_verifying);
                });
            }
        };

        new Thread(() -> {
            VerifiedApk verified = null;
            Exception error = null;
            try {
                verified = downloadAndVerifyBlocking(appContext, info, listener, cancelled);
            } catch (Exception e) {
                error = e;
            } finally {
                activeDownloadCall = null;
            }

            final VerifiedApk result = verified;
            final Exception failure = error;

            mainHandler.post(() -> {
                Activity host = activityRef.get();
                boolean canShow = canPresent(host, foregroundCheck);
                dismissOwnedDialog(progressDialog);
                activeDownloadCancel = null;
                downloadInProgress.set(false);
                if (!canShow) {
                    return;
                }
                if (cancelled.get() || failure instanceof DownloadCancelledException) {
                    return;
                }
                if (failure != null) {
                    showDownloadFailedDialog(host, info, describeError(host, failure), foregroundCheck);
                } else if (result != null) {
                    launchInstallOrRequestPermission(host, result.file, result.sha256, foregroundCheck);
                }
            });
        }, "update-apk-download").start();
    }

    private void cancelActiveDownload(AtomicBoolean cancelled) {
        if (activeDownloadCancel != cancelled) {
            return;
        }
        cancelled.set(true);
        Call call = activeDownloadCall;
        if (call != null) {
            call.cancel();
        }
    }

    private VerifiedApk downloadAndVerifyBlocking(Context appContext,
                                                  UpdateInfo info,
                                                  DownloadProgressListener listener, AtomicBoolean cancelled)
            throws IOException, UpdateCatalogException {
        if (!UpdateApkProvider.isSafeLocalApkName(info.localFileName)) {
            throw new UpdateCatalogException(UpdateCatalogException.Reason.SOURCE_REJECTED,
                    "Unsafe local APK filename");
        }

        String expectedSha256 = info.sha256;
        if (expectedSha256 == null) {
            if (info.sha256SumsUrl == null) {
                throw new UpdateCatalogException(UpdateCatalogException.Reason.CHECKSUM_MISSING,
                        "Missing SHA256SUMS.txt URL");
            }
            if (cancelled.get()) {
                throw new DownloadCancelledException();
            }
            listener.onFetchingChecksum();
            String sumsText = fetchTextWithWhitelist(
                    githubClient,
                    info.sha256SumsUrl,
                    UpdateUrlValidator::validateSha256SumsUrl,
                    true,
                    MAX_SHA256SUMS_BYTES,
                    Collections.emptyMap(),
                    cancelled);
            expectedSha256 = UpdateCatalogParser.parseSha256Sums(sumsText, info.assetName);
        }

        File updatesDir = UpdateApkProvider.getUpdatesDir(appContext);
        if (!updatesDir.isDirectory() && !updatesDir.mkdirs()) {
            throw new IOException("Unable to create updates cache directory");
        }

        File finalFile = new File(updatesDir, info.localFileName);
        File partFile = new File(updatesDir, info.localFileName + ".part");

        // Reuse already-verified cached APK if intact and SHA-256 matches exactly.
        if (finalFile.isFile() && finalFile.length() > 0 && finalFile.length() <= MAX_APK_BYTES) {
            if (cancelled.get()) {
                partFile.delete();
                throw new DownloadCancelledException();
            }
            listener.onVerifying();
            String existingHash = computeFileSha256(finalFile);
            if (constantTimeEquals(existingHash, expectedSha256)) {
                return new VerifiedApk(finalFile, expectedSha256);
            }
            if (!finalFile.delete()) {
                LimeLog.warning("AppUpdate: failed to remove stale APK before re-download");
            }
        }

        if (partFile.exists() && !partFile.delete()) {
            throw new IOException("Unable to remove stale .part file");
        }

        boolean committed = false;
        try {
            if (cancelled.get()) {
                throw new DownloadCancelledException();
            }

            try (Response response = executeWithWhitelist(
                    downloadClient,
                    info.downloadUrl,
                    UpdateUrlValidator::validateApkDownloadUrl,
                    true,
                    Collections.emptyMap(),
                    cancelled)) {
                if (!response.isSuccessful()) {
                    throw new IOException("HTTP " + response.code());
                }
                ResponseBody body = response.body();
                if (body == null) {
                    throw new IOException("Empty response body");
                }
                long contentLength = body.contentLength();
                if (contentLength > MAX_APK_BYTES) {
                    throw new UpdateCatalogException(UpdateCatalogException.Reason.SIZE_EXCEEDED,
                            "APK Content-Length exceeds 128 MiB limit");
                }

                byte[] buffer = new byte[8192];
                long downloaded = 0L;
                long lastReport = 0L;
                listener.onDownloadProgress(0L, contentLength);

                try (InputStream in = body.byteStream();
                     FileOutputStream out = new FileOutputStream(partFile)) {
                    int read;
                    while ((read = in.read(buffer)) != -1) {
                        if (cancelled.get()) {
                            throw new DownloadCancelledException();
                        }
                        downloaded += read;
                        if (downloaded > MAX_APK_BYTES) {
                            throw new UpdateCatalogException(UpdateCatalogException.Reason.SIZE_EXCEEDED,
                                    "APK stream exceeds 128 MiB limit");
                        }
                        out.write(buffer, 0, read);
                        long now = System.currentTimeMillis();
                        if (now - lastReport >= PROGRESS_THROTTLE_MS) {
                            lastReport = now;
                            listener.onDownloadProgress(downloaded, contentLength);
                        }
                    }
                    out.flush();
                }

                if (contentLength > 0 && downloaded != contentLength) {
                    throw new IOException("Incomplete APK download: " + downloaded + "/" + contentLength);
                }
                listener.onDownloadProgress(downloaded, contentLength > 0 ? contentLength : downloaded);
            }

            if (cancelled.get()) {
                throw new DownloadCancelledException();
            }

            listener.onVerifying();
            String actualSha256 = computeFileSha256(partFile);
            if (!constantTimeEquals(actualSha256, expectedSha256)) {
                throw new UpdateCatalogException(UpdateCatalogException.Reason.CHECKSUM_MISMATCH,
                        "SHA-256 mismatch");
            }

            if (cancelled.get()) {
                throw new DownloadCancelledException();
            }

            if (!partFile.renameTo(finalFile)) {
                throw new IOException("Atomic rename of verified APK failed");
            }
            committed = true;
            return new VerifiedApk(finalFile, expectedSha256);
        } finally {
            if (!committed && partFile.exists()) {
                if (!partFile.delete()) {
                    LimeLog.warning("AppUpdate: failed to delete .part file after abort");
                }
            }
        }
    }

    private void launchInstallOrRequestPermission(Activity activity, File apkFile, String expectedSha256,
                                                  ForegroundCheck foregroundCheck) {
        if (!isActivityUsable(activity)) {
            return;
        }
        if (!isOfficialBuild()) {
            showDebugBlockedDialog(activity);
            return;
        }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O
                && !activity.getPackageManager().canRequestPackageInstalls()) {
            pendingInstallOwner = new WeakReference<>(activity);
            pendingInstallFile = apkFile;
            pendingInstallSha256 = expectedSha256;
            waitingForInstallPermission = true;

            AlertDialog permDialog = new AlertDialog.Builder(activity)
                    .setTitle(R.string.update_permission_title)
                    .setMessage(R.string.update_permission_message)
                    .setPositiveButton(R.string.update_action_open_settings, (d, which) -> {
                        if (!canPresent(activity, foregroundCheck)) {
                            return;
                        }
                        try {
                            Intent settingsIntent = new Intent(
                                    Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES,
                                    Uri.parse("package:" + activity.getPackageName()));
                            activity.startActivity(settingsIntent);
                        } catch (ActivityNotFoundException e) {
                            waitingForInstallPermission = false;
                            pendingInstallFile = null;
                            pendingInstallSha256 = null;
                            Toast.makeText(activity, R.string.update_error_settings_launch, Toast.LENGTH_LONG).show();
                        }
                    })
                    .setNegativeButton(R.string.update_action_cancel, (d, which) -> {
                        waitingForInstallPermission = false;
                        pendingInstallFile = null;
                        pendingInstallSha256 = null;
                    })
                    .setOnCancelListener(d -> {
                        waitingForInstallPermission = false;
                        pendingInstallFile = null;
                        pendingInstallSha256 = null;
                    })
                    .create();
            showManagedDialog(activity, permDialog);
            return;
        }

        waitingForInstallPermission = false;
        pendingInstallFile = null;
        pendingInstallSha256 = null;
        launchSystemInstaller(activity, apkFile);
    }

    private void launchSystemInstaller(Activity activity, File apkFile) {
        if (!isActivityUsable(activity) || !isOfficialBuild()) {
            return;
        }
        try {
            Intent installIntent = new Intent(Intent.ACTION_VIEW);
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.N) {
                Uri contentUri = UpdateApkProvider.createApkUri(activity, apkFile.getName());
                installIntent.setDataAndType(contentUri, UpdateApkProvider.APK_MIME_TYPE);
                installIntent.setFlags(Intent.FLAG_ACTIVITY_NEW_TASK | Intent.FLAG_GRANT_READ_URI_PERMISSION);
            } else {
                apkFile.setReadable(true, false);
                installIntent.setDataAndType(Uri.fromFile(apkFile), UpdateApkProvider.APK_MIME_TYPE);
                installIntent.setFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
            }
            activity.startActivity(installIntent);
        } catch (ActivityNotFoundException | SecurityException | IllegalArgumentException e) {
            LimeLog.warning("AppUpdate: failed to launch installer: " + e.getMessage());
            Toast.makeText(activity, R.string.update_error_install_launch, Toast.LENGTH_LONG).show();
        }
    }

    private void showCheckFailedDialog(Activity activity, String message, ForegroundCheck foregroundCheck) {
        if (!isActivityUsable(activity)) {
            return;
        }
        AlertDialog dialog = new AlertDialog.Builder(activity)
                .setTitle(R.string.update_check_failed_title)
                .setMessage(message)
                .setPositiveButton(R.string.update_action_retry, (d, which) -> checkManually(activity, foregroundCheck))
                .setNegativeButton(R.string.update_action_close, null)
                .create();
        showManagedDialog(activity, dialog);
    }

    private void showDownloadFailedDialog(Activity activity, UpdateInfo info, String message, ForegroundCheck foregroundCheck) {
        if (!isActivityUsable(activity)) {
            return;
        }
        AlertDialog dialog = new AlertDialog.Builder(activity)
                .setTitle(R.string.update_failed_title)
                .setMessage(message)
                .setPositiveButton(R.string.update_action_retry, (d, which) -> startDownloadFlow(activity, info, foregroundCheck))
                .setNegativeButton(R.string.update_action_cancel, null)
                .create();
        showManagedDialog(activity, dialog);
    }

    private String fetchTextWithWhitelist(OkHttpClient client,
                                          String initialUrl,
                                          UrlHopValidator validator,
                                          boolean allowRedirects,
                                          int maxBytes,
                                          Map<String, String> headers,
                                          AtomicBoolean downloadCancel)
            throws IOException, UpdateCatalogException {
        try (Response response = executeWithWhitelist(
                client, initialUrl, validator, allowRedirects, headers, downloadCancel)) {
            if (!response.isSuccessful()) {
                throw new IOException("HTTP " + response.code());
            }
            ResponseBody body = response.body();
            if (body == null) {
                throw new IOException("Empty response body");
            }
            long contentLength = body.contentLength();
            if (contentLength > maxBytes) {
                throw new UpdateCatalogException(UpdateCatalogException.Reason.SIZE_EXCEEDED,
                        "Response exceeds " + maxBytes + " bytes");
            }
            byte[] buffer = new byte[4096];
            ByteArrayOutputStream out = new ByteArrayOutputStream();
            int total = 0;
            try (InputStream in = body.byteStream()) {
                int read;
                while ((read = in.read(buffer)) != -1) {
                    if (downloadCancel != null && downloadCancel.get()) {
                        throw new DownloadCancelledException();
                    }
                    total += read;
                    if (total > maxBytes) {
                        throw new UpdateCatalogException(UpdateCatalogException.Reason.SIZE_EXCEEDED,
                                "Response stream exceeds " + maxBytes + " bytes");
                    }
                    out.write(buffer, 0, read);
                }
            }
            return new String(out.toByteArray(), UTF_8);
        }
    }

    private Response executeWithWhitelist(OkHttpClient client,
                                          String initialUrl,
                                          UrlHopValidator validator,
                                          boolean allowRedirects,
                                          Map<String, String> headers,
                                          AtomicBoolean downloadCancel)
            throws IOException, UpdateCatalogException {
        int maxHops = allowRedirects ? UpdateUrlValidator.MAX_REDIRECTS : 0;
        String currentUrl = initialUrl;

        for (int hop = 0; hop <= maxHops; hop++) {
            validator.validate(currentUrl, hop);
            HttpUrl parsed = HttpUrl.parse(currentUrl);
            if (parsed == null || !parsed.isHttps() || parsed.port() != 443) {
                throw new UpdateCatalogException(UpdateCatalogException.Reason.SOURCE_REJECTED,
                        "OkHttp rejected non-HTTPS or non-443 URL");
            }

            Request.Builder reqBuilder = new Request.Builder()
                    .url(parsed)
                    .header("User-Agent", "TabletDisplay-Android/" + BuildConfig.VERSION_NAME);
            if (headers != null) {
                for (Map.Entry<String, String> entry : headers.entrySet()) {
                    reqBuilder.header(entry.getKey(), entry.getValue());
                }
            }

            Call call = client.newCall(reqBuilder.build());
            if (downloadCancel != null) {
                activeDownloadCall = call;
                if (downloadCancel.get()) {
                    call.cancel();
                    throw new DownloadCancelledException();
                }
            } else {
                activeCheckCall = call;
            }

            Response response = call.execute();
            int code = response.code();
            if (isRedirectCode(code)) {
                String location = response.header("Location");
                response.close();
                if (!allowRedirects || hop == maxHops) {
                    throw new UpdateCatalogException(UpdateCatalogException.Reason.SOURCE_REJECTED,
                            "Redirect forbidden or hop limit reached");
                }
                currentUrl = UpdateUrlValidator.resolveRedirectUrl(currentUrl, location);
                continue;
            }
            return response;
        }

        throw new UpdateCatalogException(UpdateCatalogException.Reason.SOURCE_REJECTED,
                "Redirect loop exceeded limit");
    }

    private static boolean isRedirectCode(int code) {
        return code == 301 || code == 302 || code == 303 || code == 307 || code == 308;
    }

    private static String computeFileSha256(File file) throws IOException {
        MessageDigest digest;
        try {
            digest = MessageDigest.getInstance("SHA-256");
        } catch (NoSuchAlgorithmException e) {
            throw new IOException("SHA-256 unavailable", e);
        }
        byte[] buf = new byte[8192];
        try (FileInputStream in = new FileInputStream(file)) {
            int read;
            while ((read = in.read(buf)) != -1) {
                digest.update(buf, 0, read);
            }
        }
        byte[] hash = digest.digest();
        StringBuilder hex = new StringBuilder(hash.length * 2);
        for (byte b : hash) {
            hex.append(Character.forDigit((b >> 4) & 0xF, 16));
            hex.append(Character.forDigit(b & 0xF, 16));
        }
        return hex.toString();
    }

    private static boolean constantTimeEquals(String a, String b) {
        if (a == null || b == null) {
            return false;
        }
        return MessageDigest.isEqual(a.getBytes(US_ASCII), b.getBytes(US_ASCII));
    }

    private static String formatBytes(long bytes) {
        if (bytes < 0) {
            return "0 KB";
        }
        if (bytes >= 1024L * 1024L) {
            return String.format(Locale.US, "%.1f MB", bytes / (1024.0 * 1024.0));
        }
        return String.format(Locale.US, "%.0f KB", bytes / 1024.0);
    }

    private static String describeError(Context context, Exception error) {
        if (error instanceof UpdateCatalogException) {
            UpdateCatalogException.Reason reason = ((UpdateCatalogException) error).getReason();
            switch (reason) {
                case CHECKSUM_MISMATCH:
                    return context.getString(R.string.update_error_checksum_mismatch);
                case CHECKSUM_MISSING:
                    return context.getString(R.string.update_error_checksum_missing);
                case SIZE_EXCEEDED:
                    return context.getString(R.string.update_error_size_exceeded);
                case SOURCE_REJECTED:
                case INVALID_CATALOG:
                default:
                    return context.getString(R.string.update_error_source_rejected);
            }
        }
        if (error instanceof SocketTimeoutException) {
            return context.getString(R.string.update_error_timeout);
        }
        String msg = error.getMessage();
        if (msg != null && (msg.contains("rename") || msg.contains("cache") || msg.contains(".part")
                || msg.contains("ENOSPC") || msg.contains("No space"))) {
            return context.getString(R.string.update_error_storage);
        }
        return context.getString(R.string.update_error_network);
    }

    private void showManagedDialog(Activity activity, AlertDialog dialog) {
        dismissManagedDialog();
        if (!isActivityUsable(activity)) {
            return;
        }
        activeDialog = dialog;
        activeDialogOwner = new WeakReference<>(activity);
        dialog.setOnDismissListener(d -> {
            if (activeDialog == dialog) {
                activeDialog = null;
                activeDialogOwner = null;
            }
        });
        dialog.show();
    }

    private void dismissManagedDialog() {
        AlertDialog dialog = activeDialog;
        activeDialog = null;
        activeDialogOwner = null;
        if (dialog != null) {
            try {
                if (dialog.isShowing()) {
                    dialog.dismiss();
                }
            } catch (IllegalArgumentException ignored) {
                // Window already detached
            }
        }
    }

    private boolean hasUpdateWindowFocus(Activity activity) {
        return activity != null && (activity.hasWindowFocus()
                || (activeDialogOwner != null && activeDialogOwner.get() == activity
                && activeDialog != null && activeDialog.getWindow() != null
                && activeDialog.getWindow().getDecorView().hasWindowFocus()));
    }

    private void dismissOwnedDialog(AlertDialog dialog) {
        if (activeDialog == dialog) {
            dismissManagedDialog();
        }
    }

    private static boolean isOfficialBuild() {
        return !BuildConfig.DEBUG && !BuildConfig.ROOT_BUILD
                && "com.tabletdisplay.viewer".equals(BuildConfig.APPLICATION_ID);
    }

    private static boolean canPresent(Activity activity, ForegroundCheck foregroundCheck) {
        return isActivityUsable(activity) && foregroundCheck.canPresentAutoDialog();
    }

    private static boolean isActivityUsable(Activity activity) {
        if (activity == null || activity.isFinishing()) {
            return false;
        }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.JELLY_BEAN_MR1 && activity.isDestroyed()) {
            return false;
        }
        return true;
    }
}
