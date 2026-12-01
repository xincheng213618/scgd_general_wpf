package com.colorvision.xcviewer;

import android.Manifest;
import android.app.Activity;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.widget.Toast;

/** Owns the pairing QR scanner handoff and the camera permission recovery guidance. */
final class OperationsPairingScan {
    static final String EXTRA_PAIRING_PAYLOAD = "operations_pairing_payload";

    private final Activity activity;
    private final AppPreferences preferences;
    private final int requestCode;
    private final String cancellationMessage;
    private final Listener listener;

    OperationsPairingScan(Activity activity, AppPreferences preferences, int requestCode,
            String cancellationMessage, Listener listener) {
        this.activity = activity;
        this.preferences = preferences;
        this.requestCode = requestCode;
        this.cancellationMessage = cancellationMessage;
        this.listener = listener;
    }

    void start() {
        if (canRequestCamera()) {
            preferences.saveCameraPermissionBlocked(false);
        } else if (preferences.isCameraPermissionBlocked()) {
            showScannerFailure(QrScanFailurePresentation.CAMERA_PERMISSION_BLOCKED);
            return;
        }
        activity.startActivityForResult(new Intent(activity, QrScanActivity.class), requestCode);
    }

    void onResume() {
        if (canRequestCamera()) {
            preferences.saveCameraPermissionBlocked(false);
        }
    }

    private boolean canRequestCamera() {
        return activity.checkSelfPermission(Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED
                || activity.shouldShowRequestPermissionRationale(Manifest.permission.CAMERA);
    }

    boolean onActivityResult(int receivedCode, int resultCode, Intent result) {
        if (receivedCode != requestCode) {
            return false;
        }
        if (resultCode == Activity.RESULT_OK && result != null) {
            preferences.saveCameraPermissionBlocked(false);
            acceptScannedPayload(result.getStringExtra(QrScanActivity.EXTRA_QR_RESULT));
            return true;
        }
        String failure = result == null ? "" : result.getStringExtra(QrScanActivity.EXTRA_SCAN_FAILURE);
        if (failure != null && !failure.isEmpty()) {
            showScannerFailure(failure);
        } else {
            Toast.makeText(activity, cancellationMessage, Toast.LENGTH_SHORT).show();
        }
        return true;
    }

    private void acceptScannedPayload(String raw) {
        String payload = raw == null ? "" : raw.trim();
        if (!OperationsPairingPayload.isPairingInput(payload)) {
            showPairingFailure(PairingFailurePresentation.INVALID_QR);
            return;
        }
        try {
            OperationsPairingPayload.parse(payload);
            listener.onPairingCode(payload);
        } catch (Exception failure) {
            showPairingFailure(PairingFailurePresentation.reasonFor(failure));
        }
    }

    void showHelp() {
        PairingHelpDialog.show(activity, this::start);
    }

    private void showScannerFailure(String reason) {
        preferences.saveCameraPermissionBlocked(
                QrScanFailurePresentation.CAMERA_PERMISSION_BLOCKED.equals(reason));
        QrScanRecoveryDialog.show(activity, reason, this::start);
    }

    private void showPairingFailure(String reason) {
        PairingScanRecoveryDialog.show(activity, reason, this::start);
    }

    static String consumeLaunchPayload(Intent intent) {
        String payload = intent.getStringExtra(EXTRA_PAIRING_PAYLOAD);
        intent.removeExtra(EXTRA_PAIRING_PAYLOAD);
        return payload;
    }

    interface Listener {
        void onPairingCode(String payload);
    }
}
