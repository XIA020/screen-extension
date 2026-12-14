package com.limelight;

import android.content.ContentProvider;
import android.content.ContentResolver;
import android.content.ContentValues;
import android.content.Context;
import android.database.Cursor;
import android.database.MatrixCursor;
import android.net.Uri;
import android.os.ParcelFileDescriptor;
import android.provider.OpenableColumns;

import java.io.File;
import java.io.FileNotFoundException;
import java.io.IOException;
import java.util.List;
import java.util.regex.Pattern;

/**
 * Read-only ContentProvider that exposes verified update APKs under cacheDir/updates
 * to the Android PackageInstaller without requiring androidx FileProvider.
 */
public class UpdateApkProvider extends ContentProvider {
    public static final String APK_MIME_TYPE = "application/vnd.android.package-archive";
    public static final String UPDATES_DIR_NAME = "updates";

    private static final Pattern SAFE_APK_NAME_PATTERN =
            Pattern.compile("^TabletDisplay-Android-[0-9]+(?:\\.[0-9]+){1,2}\\.apk$");

    private static final String[] DEFAULT_PROJECTION = new String[] {
            OpenableColumns.DISPLAY_NAME,
            OpenableColumns.SIZE
    };

    public static String getAuthority(Context context) {
        return context.getPackageName() + ".updateprovider";
    }

    public static File getUpdatesDir(Context context) {
        return new File(context.getCacheDir(), UPDATES_DIR_NAME);
    }

    public static boolean isSafeLocalApkName(String fileName) {
        return fileName != null && SAFE_APK_NAME_PATTERN.matcher(fileName).matches();
    }

    public static Uri createApkUri(Context context, String fileName) {
        if (context == null) {
            throw new IllegalArgumentException("context must not be null");
        }
        if (!isSafeLocalApkName(fileName)) {
            throw new IllegalArgumentException("Invalid update APK file name");
        }
        return new Uri.Builder()
                .scheme(ContentResolver.SCHEME_CONTENT)
                .authority(getAuthority(context))
                .appendPath(fileName)
                .build();
    }

    @Override
    public boolean onCreate() {
        return true;
    }

    @Override
    public String getType(Uri uri) {
        return APK_MIME_TYPE;
    }

    @Override
    public Cursor query(Uri uri, String[] projection, String selection,
                        String[] selectionArgs, String sortOrder) {
        String[] cols = (projection != null && projection.length > 0)
                ? projection
                : DEFAULT_PROJECTION;
        MatrixCursor cursor = new MatrixCursor(cols, 1);
        File file;
        try {
            file = resolveValidatedApkFile(uri);
        } catch (FileNotFoundException e) {
            return cursor;
        }

        Object[] row = new Object[cols.length];
        for (int i = 0; i < cols.length; i++) {
            String col = cols[i];
            if (OpenableColumns.DISPLAY_NAME.equals(col)) {
                row[i] = file.getName();
            } else if (OpenableColumns.SIZE.equals(col)) {
                row[i] = file.length();
            } else {
                row[i] = null;
            }
        }
        cursor.addRow(row);
        return cursor;
    }

    @Override
    public ParcelFileDescriptor openFile(Uri uri, String mode) throws FileNotFoundException {
        if (!"r".equals(mode)) {
            throw new SecurityException("UpdateApkProvider only allows read mode");
        }
        File target = resolveValidatedApkFile(uri);
        return ParcelFileDescriptor.open(target, ParcelFileDescriptor.MODE_READ_ONLY);
    }

    @Override
    public Uri insert(Uri uri, ContentValues values) {
        throw new UnsupportedOperationException("UpdateApkProvider is read-only");
    }

    @Override
    public int delete(Uri uri, String selection, String[] selectionArgs) {
        throw new UnsupportedOperationException("UpdateApkProvider is read-only");
    }

    @Override
    public int update(Uri uri, ContentValues values, String selection, String[] selectionArgs) {
        throw new UnsupportedOperationException("UpdateApkProvider is read-only");
    }

    private File resolveValidatedApkFile(Uri uri) throws FileNotFoundException {
        Context context = getContext();
        if (context == null || uri == null) {
            throw new FileNotFoundException("Invalid context or URI");
        }
        if (!ContentResolver.SCHEME_CONTENT.equals(uri.getScheme())) {
            throw new FileNotFoundException("Unsupported URI scheme");
        }
        if (!getAuthority(context).equals(uri.getAuthority())) {
            throw new FileNotFoundException("Invalid authority");
        }

        List<String> segments = uri.getPathSegments();
        if (segments == null || segments.size() != 1) {
            throw new FileNotFoundException("Expected single path segment");
        }

        String fileName = segments.get(0);
        if (!isSafeLocalApkName(fileName)) {
            throw new FileNotFoundException("Unsafe APK file name");
        }

        try {
            File updatesDir = getUpdatesDir(context).getCanonicalFile();
            File target = new File(updatesDir, fileName).getCanonicalFile();
            File parent = target.getParentFile();
            String dirPrefix = updatesDir.getPath();
            if (!dirPrefix.endsWith(File.separator)) {
                dirPrefix = dirPrefix + File.separator;
            }
            if (parent == null || !parent.equals(updatesDir) || !target.getPath().startsWith(dirPrefix)) {
                throw new FileNotFoundException("Path escapes updates directory");
            }
            if (!target.isFile()) {
                throw new FileNotFoundException("APK file does not exist");
            }
            return target;
        } catch (IOException e) {
            FileNotFoundException fnf = new FileNotFoundException("Failed to resolve APK path");
            fnf.initCause(e);
            throw fnf;
        }
    }
}
