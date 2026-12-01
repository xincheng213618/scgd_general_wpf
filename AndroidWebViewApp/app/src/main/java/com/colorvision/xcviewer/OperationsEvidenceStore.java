package com.colorvision.xcviewer;

import android.content.Context;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.net.Uri;

import androidx.core.content.FileProvider;

import java.io.File;
import java.io.FileOutputStream;
import java.util.Arrays;

final class OperationsEvidenceStore {
    private static final String REMOTE_FILE_PREFIX = "ColorVision-remote-window-snapshot-";
    private static final int MAX_DIAGNOSTIC_BYTES = 2 * 1024 * 1024;
    private static final int MAX_SNAPSHOT_BYTES = 1536 * 1024;
    private static final int MAX_SNAPSHOT_DIMENSION = 1280;

    private final Context context;

    OperationsEvidenceStore(Context context) {
        this.context = context.getApplicationContext();
    }

    File readDiagnostic(OperationsApiClient direct, String jobId) throws Exception {
        byte[] data = direct.getBytes(jobPath(jobId, "diagnostic-bundle"), MAX_DIAGNOSTIC_BYTES);
        try {
            return saveCopy(data, "ColorVision-diagnostics-", ".zip", "diagnostic_share_cache_unavailable");
        } finally {
            Arrays.fill(data, (byte) 0);
        }
    }

    Snapshot readSnapshot(OperationsDirectJobProtocol.Target target, String jobId) throws Exception {
        byte[] data = target.getBytes(
                jobPath(jobId, "window-snapshot"), MAX_SNAPSHOT_BYTES, "image/jpeg", "window_snapshot");
        try {
            return cacheSnapshot(data, "ColorVision-window-snapshot-", false);
        } finally {
            Arrays.fill(data, (byte) 0);
        }
    }

    Snapshot readRemoteSnapshot(OperationsRemoteTaskController.Page page,
            OperationsRemoteWindowSnapshot.Receipt receipt) throws Exception {
        if (!OperationsE2eIdentity.isSupported()) {
            throw new UnsupportedOperationException("window_snapshot_e2e_requires_android_31");
        }
        String taskId = page.task.taskId;
        OperationsE2eIdentity identity = new OperationsE2eIdentity(page.hostId);
        String recipientPublicKey = identity.getPublicKeySpki();
        byte[] sealed = null;
        byte[] sharedSecret = null;
        byte[] plaintext = null;
        try {
            sealed = page.client.downloadWindowSnapshot(taskId, receipt.sealedBytes, receipt.sealedSha256);
            sharedSecret = identity.deriveSharedSecret(receipt.hostEphemeralPublicKeySpki);
            plaintext = OperationsRemoteWindowSnapshot.decrypt(sealed, sharedSecret, receipt,
                    page.hostId, page.deviceId, taskId, page.task.idempotencyKey, recipientPublicKey);
            return cacheSnapshot(plaintext, REMOTE_FILE_PREFIX + taskId + "-", true);
        } finally {
            clearBytes(sealed);
            clearBytes(sharedSecret);
            clearBytes(plaintext);
        }
    }

    private Snapshot cacheSnapshot(byte[] data, String prefix, boolean remote) throws Exception {
        Bitmap bitmap = null;
        File file = null;
        try {
            BitmapFactory.Options bounds = new BitmapFactory.Options();
            bounds.inJustDecodeBounds = true;
            BitmapFactory.decodeByteArray(data, 0, data.length, bounds);
            if (bounds.outWidth <= 0 || bounds.outHeight <= 0
                    || (remote && !"image/jpeg".equalsIgnoreCase(bounds.outMimeType))
                    || Math.max(bounds.outWidth, bounds.outHeight) > MAX_SNAPSHOT_DIMENSION) {
                throw new IllegalStateException("window_snapshot_dimensions_rejected");
            }
            bitmap = BitmapFactory.decodeByteArray(data, 0, data.length);
            if (bitmap == null || (remote && (bitmap.getWidth() != bounds.outWidth
                    || bitmap.getHeight() != bounds.outHeight))) {
                throw new IllegalStateException("window_snapshot_format_rejected");
            }
            file = saveCopy(data, prefix, ".jpg", "window_snapshot_cache_unavailable");
            Uri uri = fileUri(file, "ColorVision-window-snapshot.jpg");
            return new Snapshot(bitmap, file, uri, data.length);
        } catch (Exception failure) {
            if (bitmap != null) {
                bitmap.recycle();
            }
            if (file != null) {
                file.delete();
            }
            throw failure;
        }
    }

    void clearRemoteSnapshots() {
        File directory = new File(context.getCacheDir(), "diagnostic-share");
        File[] files = directory.listFiles((parent, name) ->
                name.startsWith(REMOTE_FILE_PREFIX) && name.endsWith(".jpg"));
        if (files != null) {
            for (File file : files) {
                file.delete();
            }
        }
    }

    void clearRemoteSnapshotSecrets(String hostId) {
        if (OperationsRelayPolicy.isSafeIdentifier(hostId)) {
            try {
                new OperationsE2eIdentity(hostId).delete();
            } catch (Exception ignored) {
            }
        }
        clearRemoteSnapshots();
    }

    Uri diagnosticUri(File file) {
        return fileUri(file, "ColorVision-diagnostics.zip");
    }

    private Uri fileUri(File file, String displayName) {
        return FileProvider.getUriForFile(
                context, context.getPackageName() + ".fileprovider", file, displayName);
    }

    private File saveCopy(byte[] data, String prefix, String suffix, String cacheError) throws Exception {
        File file = null;
        boolean written = false;
        try {
            File directory = new File(context.getCacheDir(), "diagnostic-share");
            if ((!directory.exists() && !directory.mkdirs()) || !directory.isDirectory()) {
                throw new IllegalStateException(cacheError);
            }
            file = File.createTempFile(prefix, suffix, directory);
            try (FileOutputStream output = new FileOutputStream(file, false)) {
                output.write(data);
            }
            written = true;
            return file;
        } finally {
            if (!written && file != null) {
                file.delete();
            }
        }
    }

    private static String jobPath(String jobId, String evidence) {
        return "/ops/v1/jobs/" + jobId + "/" + evidence;
    }

    private static void clearBytes(byte[] data) {
        if (data != null) {
            Arrays.fill(data, (byte) 0);
        }
    }

    static final class Snapshot {
        final Bitmap bitmap;
        final File file;
        final Uri uri;
        final int bytes;

        Snapshot(Bitmap bitmap, File file, Uri uri, int bytes) {
            this.bitmap = bitmap;
            this.file = file;
            this.uri = uri;
            this.bytes = bytes;
        }

        void discard() {
            bitmap.recycle();
            file.delete();
        }
    }
}
