package com.colorvision.xcviewer;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.app.Service;
import android.content.Context;
import android.content.Intent;
import android.content.pm.ServiceInfo;
import android.net.ConnectivityManager;
import android.net.Network;
import android.net.NetworkCapabilities;
import android.net.NetworkRequest;
import android.net.Uri;
import android.os.Build;
import android.os.Handler;
import android.os.IBinder;
import android.os.Looper;
import android.os.SystemClock;
import android.util.Log;

import androidx.core.app.NotificationCompat;
import androidx.core.app.ServiceCompat;
import androidx.core.content.ContextCompat;

import org.json.JSONObject;

import java.io.File;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

public final class OperationsWatchService extends Service {
    private static final String ACTION_START =
            "com.colorvision.xcviewer.action.START_OPERATIONS_WATCH";
    private static final String ACTION_REFRESH_CONNECTION =
            "com.colorvision.xcviewer.action.REFRESH_OPERATIONS_CONNECTION";
    private static final String ACTION_CHECK_NOW =
            "com.colorvision.xcviewer.action.CHECK_OPERATIONS_NOW";
    private static final String NOTIFICATION_CHANNEL_ID = "operations_watch";
    static final String ATTENTION_CHANNEL_ID = "operations_attention";
    private static final int NOTIFICATION_ID = 22023;
    private static final int LEGACY_ATTENTION_NOTIFICATION_ID = 22024;
    static final int ATTENTION_NOTIFICATION_ID = 22024;
    private static final int REMINDER_TEST_NOTIFICATION_ID = 22025;
    private static final int CHECK_NOW_REQUEST_CODE = 22026;
    private static final int FLEET_CONNECT_TIMEOUT_MILLISECONDS = 4_000;
    private static final int FLEET_READ_TIMEOUT_MILLISECONDS = 6_000;
    private static final String LOG_TAG = "CVOperationsWatch";

    private final Handler handler = new Handler(Looper.getMainLooper());
    private final ExecutorService executor = Executors.newSingleThreadExecutor();
    private final Runnable scheduledCheck = this::runCheck;
    private AppPreferences preferences;
    private OperationsApiClient client;
    private String clientProfileKey = "";
    private OperationsRelayApiClient relayClient;
    private String relayClientProfileKey = "";
    private boolean monitoring;
    private boolean checkInFlight;
    private boolean checkAgainAfterCurrent;
    private int checkGeneration;
    private String checkedPairingKey = "";
    private int consecutiveFailures;
    private long firstFailureAtElapsedMilliseconds;
    private boolean offlineConfirmed;
    private boolean hasCompletedCheck;
    private final Map<String, SecondaryFailure> secondaryFailures = new HashMap<>();
    private ConnectivityManager connectivityManager;
    private ConnectivityManager.NetworkCallback networkCallback;
    private boolean networkCallbackRegistered;

    static void start(Context context) {
        AppPreferences preferences = new AppPreferences(context);
        if (!OperationsWatchPreferencePolicy.shouldRun(
                preferences.hasOperationsProfile(),
                preferences.isOperationsWatchUserEnabled())) {
            return;
        }
        Intent intent = new Intent(context, OperationsWatchService.class).setAction(ACTION_START);
        ContextCompat.startForegroundService(context, intent);
    }

    static void stopForProfileRemoval(Context context, String hostId) {
        context.stopService(new Intent(context, OperationsWatchService.class));
        NotificationManager manager = context.getSystemService(NotificationManager.class);
        if (manager != null) {
            manager.cancel(LEGACY_ATTENTION_NOTIFICATION_ID);
        }
        dismissAttentionNotification(context, hostId);
    }

    static void stopForUserPreference(Context context) {
        stopAndClearNotifications(context);
    }

    private static void stopAndClearNotifications(Context context) {
        context.stopService(new Intent(context, OperationsWatchService.class));
        NotificationManager manager = context.getSystemService(NotificationManager.class);
        if (manager != null) {
            manager.cancel(LEGACY_ATTENTION_NOTIFICATION_ID);
            for (OperationsProfileRegistry.Profile profile
                    : new AppPreferences(context).getOperationsProfiles()) {
                manager.cancel(
                        OperationsBackgroundFleetPolicy.attentionNotificationTag(profile.hostId),
                        ATTENTION_NOTIFICATION_ID);
            }
        }
    }

    static boolean postReminderTest(Context context) {
        if (!NotificationPermissionPolicy.canPostAttention(
                Build.VERSION.SDK_INT,
                NotificationPermissionState.hasRuntimePermission(context),
                NotificationPermissionState.appNotificationsEnabled(context),
                NotificationPermissionState.attentionChannelEnabled(context))) {
            return false;
        }
        createNotificationChannels(context);
        if (!NotificationPermissionState.attentionChannelEnabled(context)) {
            return false;
        }
        Context applicationContext = context.getApplicationContext();
        AppPreferences preferences = new AppPreferences(applicationContext);
        String hostId = preferences.getOperationsHostId();
        String attentionFocus = OperationsAttentionFocus.fromWatchState(
                preferences.getOperationsWatchState());
        boolean testProblemFocus = preferences.hasOperationsProfile()
                && OperationsRelayPolicy.isSafeIdentifier(hostId)
                && !attentionFocus.isEmpty();
        Intent openIntent;
        String body;
        if (testProblemFocus) {
            openIntent = new Intent(applicationContext, OperationsActivity.class)
                    .addFlags(Intent.FLAG_ACTIVITY_CLEAR_TOP | Intent.FLAG_ACTIVITY_SINGLE_TOP)
                    .putExtra(OperationsActivity.EXTRA_SELECT_HOST_ID, hostId)
                    .putExtra(
                            OperationsActivity.EXTRA_OPEN_DESTINATION,
                            OperationsWatchPolicy.DESTINATION_TRIAGE)
                    .putExtra(OperationsActivity.EXTRA_ATTENTION_FOCUS, attentionFocus)
                    .setData(Uri.parse("colorvision://operations/reminder-test/"
                            + Uri.encode(hostId) + '/' + Uri.encode(attentionFocus)));
            body = applicationContext.getString(
                    R.string.operations_reminder_test_attention_notification_body,
                    OperationsAttentionFocus.label(attentionFocus));
        } else {
            openIntent = new Intent(applicationContext, MainActivity.class)
                    .addFlags(Intent.FLAG_ACTIVITY_CLEAR_TOP | Intent.FLAG_ACTIVITY_SINGLE_TOP)
                    .putExtra(MainActivity.EXTRA_START_TAB, MainActivity.TAB_SETTINGS);
            body = applicationContext.getString(
                    R.string.operations_reminder_test_notification_body);
        }
        PendingIntent contentIntent = PendingIntent.getActivity(
                applicationContext,
                2,
                openIntent,
                PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE);
        Notification notification = new NotificationCompat.Builder(
                applicationContext, ATTENTION_CHANNEL_ID)
                .setSmallIcon(R.drawable.ic_devices_24)
                .setContentTitle(applicationContext.getString(
                        R.string.operations_reminder_test_notification_title))
                .setContentText(body)
                .setStyle(new NotificationCompat.BigTextStyle().bigText(body))
                .setContentIntent(contentIntent)
                .setCategory(NotificationCompat.CATEGORY_STATUS)
                .setVisibility(NotificationCompat.VISIBILITY_PRIVATE)
                .setAutoCancel(true)
                .setOnlyAlertOnce(false)
                .setPriority(NotificationCompat.PRIORITY_DEFAULT)
                .build();
        NotificationManager manager = applicationContext.getSystemService(
                NotificationManager.class);
        if (manager == null) {
            return false;
        }
        try {
            manager.notify(REMINDER_TEST_NOTIFICATION_ID, notification);
            return true;
        } catch (SecurityException ex) {
            Log.w(LOG_TAG, "operations_reminder_test_denied", ex);
            return false;
        }
    }

    static void refreshConnectionPreference(Context context) {
        AppPreferences preferences = new AppPreferences(context);
        if (!OperationsWatchPreferencePolicy.shouldRun(
                preferences.hasOperationsProfile(),
                preferences.isOperationsWatchUserEnabled())) {
            return;
        }
        Intent intent = new Intent(context, OperationsWatchService.class)
                .setAction(ACTION_REFRESH_CONNECTION);
        ContextCompat.startForegroundService(context, intent);
    }

    static void restartForProfileChange(Context context) {
        context.stopService(new Intent(context, OperationsWatchService.class));
        start(context);
    }

    static void dismissAttentionNotification(Context context, String hostId) {
        if (context == null || !OperationsRelayPolicy.isSafeIdentifier(hostId)) {
            return;
        }
        NotificationManager manager = context.getSystemService(NotificationManager.class);
        if (manager == null) {
            return;
        }
        if (hostId.equals(new AppPreferences(context).getOperationsHostId())) {
            manager.cancel(LEGACY_ATTENTION_NOTIFICATION_ID);
        }
        manager.cancel(
                OperationsBackgroundFleetPolicy.attentionNotificationTag(hostId),
                ATTENTION_NOTIFICATION_ID);
    }

    @Override
    public void onCreate() {
        super.onCreate();
        preferences = new AppPreferences(this);
        createNotificationChannels(this);
        registerNetworkCallback();
    }

    @Override
    public int onStartCommand(Intent intent, int flags, int startId) {
        if (!OperationsWatchPreferencePolicy.shouldRun(
                preferences.hasOperationsProfile(),
                preferences.isOperationsWatchUserEnabled())) {
            stopMonitoring(true);
            return START_NOT_STICKY;
        }

        String action = intent == null ? "" : intent.getAction();
        boolean refreshRequested = ACTION_REFRESH_CONNECTION.equals(action);
        boolean checkNowRequested = ACTION_CHECK_NOW.equals(action);
        if (checkNowRequested) {
            Log.i(LOG_TAG, "operations_watch_check_now_requested");
        }
        if (!monitoring) {
            monitoring = true;
            startInForeground(checkNowRequested
                    ? getString(R.string.operations_watch_checking_now)
                    : "正在连接已配对主机…");
            handler.post(scheduledCheck);
        } else if (refreshRequested || checkNowRequested) {
            if (checkNowRequested) {
                updateNotification(getString(R.string.operations_watch_checking_now), true);
            }
            requestImmediateCheck();
        }
        return START_STICKY;
    }

    @Override
    public IBinder onBind(Intent intent) {
        return null;
    }

    @Override
    public void onDestroy() {
        monitoring = false;
        checkGeneration++;
        handler.removeCallbacks(scheduledCheck);
        unregisterNetworkCallback();
        executor.shutdownNow();
        super.onDestroy();
    }

    private void registerNetworkCallback() {
        connectivityManager = getSystemService(ConnectivityManager.class);
        if (connectivityManager == null) {
            return;
        }
        networkCallback = new ConnectivityManager.NetworkCallback() {
            @Override
            public void onAvailable(Network network) {
                requestImmediateCheckAfterNetworkChange();
            }

            @Override
            public void onLost(Network network) {
                requestImmediateCheckAfterNetworkChange();
            }
        };
        try {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.N) {
                connectivityManager.registerDefaultNetworkCallback(networkCallback);
            } else {
                NetworkRequest request = new NetworkRequest.Builder()
                        .addCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)
                        .build();
                connectivityManager.registerNetworkCallback(request, networkCallback);
            }
            networkCallbackRegistered = true;
            Log.i(LOG_TAG, "operations_watch_network_callback_registered");
        } catch (RuntimeException ignored) {
            networkCallback = null;
            Log.w(LOG_TAG, "operations_watch_network_callback_unavailable");
        }
    }

    private void unregisterNetworkCallback() {
        if (!networkCallbackRegistered || connectivityManager == null || networkCallback == null) {
            return;
        }
        try {
            connectivityManager.unregisterNetworkCallback(networkCallback);
        } catch (RuntimeException ignored) {
        }
        networkCallbackRegistered = false;
        networkCallback = null;
    }

    private void requestImmediateCheckAfterNetworkChange() {
        handler.post(this::requestImmediateCheck);
    }

    private void requestImmediateCheck() {
        OperationsWatchCheckRequestPolicy.Decision decision =
                OperationsWatchCheckRequestPolicy.decide(monitoring, checkInFlight);
        if (decision == OperationsWatchCheckRequestPolicy.Decision.IGNORE) {
            return;
        }
        handler.removeCallbacks(scheduledCheck);
        if (decision == OperationsWatchCheckRequestPolicy.Decision.RUN_AFTER_CURRENT) {
            checkAgainAfterCurrent = true;
            return;
        }
        handler.post(scheduledCheck);
    }

    private void runCheck() {
        if (!monitoring || checkInFlight) {
            return;
        }
        OperationsProfileRegistry.Profile profile = preferences.activeOperationsProfile();
        if (profile == null || profile.revoked) {
            stopMonitoring(true);
            return;
        }

        String pairingKey = profile.hostId + "\n" + profile.pairingRevision;
        if (!pairingKey.equals(checkedPairingKey)) {
            checkedPairingKey = pairingKey;
            resetCheckHistory(profile.watchHistory);
        }
        checkInFlight = true;
        int generation = ++checkGeneration;
        String deviceId = preferences.getOrCreateDeviceId();
        executor.execute(() -> {
            OperationsDirectMonitorRead direct = new OperationsDirectMonitorRead(
                    path -> getClient(profile, deviceId).get(path));
            OperationsConnectionProbe.Result result = OperationsConnectionProbe.run(
                    OperationsConnectionPreference.prefersRelay(profile.connectionPreference),
                    direct,
                    () -> getRelayClient(profile, deviceId).getSnapshot(),
                    System::currentTimeMillis);
            postCheckCompletion(generation, profile, result, direct.hasMonitor());
            switch (result.channel) {
                case DIRECT:
                case RELAY_FRESH:
                case RELAY_STALE:
                    runSecondaryProfileCheck(profile.hostId, deviceId);
                    break;
                default:
                    break;
            }
        });
    }

    private void postCheckCompletion(int generation, OperationsProfileRegistry.Profile checked,
            OperationsConnectionProbe.Result result, boolean hasDirectMonitor) {
        handler.post(() -> {
            if (!monitoring) {
                return;
            }
            OperationsProfileRegistry.Profile profile = preferences.activeOperationsProfile();
            String activeHostId = profile == null || profile.revoked ? "" : profile.hostId;
            if (!OperationsWatchPolicy.isCurrentProfileCheck(
                    checked.hostId, activeHostId, generation, checkGeneration)
                    || !matchesCheckedPairing(checked, profile)) {
                if (generation == checkGeneration) {
                    checkInFlight = false;
                    checkAgainAfterCurrent = false;
                    handler.removeCallbacks(scheduledCheck);
                    handler.post(scheduledCheck);
                }
                return;
            }
            switch (result.channel) {
                case DIRECT:
                    completeSuccessfulCheck(profile, hasDirectMonitor
                            ? result.directResponse.optJSONObject("data") : null);
                    break;
                case RELAY_FRESH:
                case RELAY_STALE:
                    completeRemoteCheck(profile, relayCheck(result.relayResponse,
                            result.channel == OperationsConnectionProbe.Channel.RELAY_FRESH));
                    break;
                case REVOKED:
                    completeRevokedCheck(profile);
                    break;
                case UNAVAILABLE:
                    completeFailedCheck(profile);
                    break;
            }
        });
    }

    private RelayCheck relayCheck(JSONObject response, boolean hostFresh) {
        JSONObject host = response.optJSONObject("host");
        JSONObject snapshot = host == null ? null : host.optJSONObject("snapshot");
        JSONObject monitor = snapshot == null ? null : snapshot.optJSONObject("monitor");
        if (!hostFresh || monitor == null) {
            return new RelayCheck(
                    hostFresh,
                    "",
                    "",
                    OperationsMonitorEvidenceRevision.Evidence.EMPTY);
        }
        String attentionKey = OperationsMonitorClassifier.attentionKey(monitor);
        return new RelayCheck(
                true,
                OperationsMonitorClassifier.status(monitor),
                attentionKey,
                OperationsMonitorClassifier.evidence(monitor, attentionKey));
    }

    private void runSecondaryProfileCheck(String activeHostId, String deviceId) {
        long nowMilliseconds = System.currentTimeMillis();
        OperationsProfileRegistry.Profile profile =
                OperationsBackgroundFleetPolicy.selectSecondaryProfile(
                        preferences.getOperationsProfiles(), activeHostId, nowMilliseconds);
        if (profile == null) {
            return;
        }
        OperationsProfileMonitorProbe.Result result = OperationsProfileMonitorProbe.check(
                profile,
                deviceId,
                FLEET_CONNECT_TIMEOUT_MILLISECONDS,
                FLEET_READ_TIMEOUT_MILLISECONDS,
                nowMilliseconds);
        handler.post(() -> completeSecondaryProfileCheck(profile, result));
    }

    private void completeSecondaryProfileCheck(
            OperationsProfileRegistry.Profile checked, OperationsProfileMonitorProbe.Result result) {
        if (!monitoring) {
            return;
        }
        String hostId = checked.hostId;
        OperationsProfileRegistry.Profile profile = findUsableProfile(hostId);
        if (profile == null) {
            secondaryFailures.remove(hostId);
            return;
        }
        if (!matchesCheckedPairing(checked, profile)
                || preferences.isActiveOperationsPairing(hostId, checked.pairingRevision)) {
            return;
        }
        long nowMilliseconds = System.currentTimeMillis();
        String previousState = OperationsBackgroundFleetPolicy.latestState(
                profile.watchHistory, nowMilliseconds);
        if (result.revoked) {
            if (!preferences.markOperationsProfileRevoked(hostId, profile.pairingRevision)) {
                return;
            }
            secondaryFailures.remove(hostId);
            clearRemoteWindowSnapshotSecrets(hostId);
            preferences.saveOperationsWatchEvidence(
                    hostId, "", OperationsMonitorEvidenceRevision.Evidence.EMPTY);
            preferences.recordOperationsProfileWatchState(
                    hostId, OperationsWatchHistory.STATE_REVOKED, nowMilliseconds);
            postAttentionNotification(
                    hostId,
                    preferences.getOperationsProfileLabel(hostId),
                    OperationsWatchPolicy.ATTENTION_REVOKED,
                    false);
            Log.w(LOG_TAG, "operations_watch_secondary_revoked");
            return;
        }
        if (!result.reachable) {
            completeSecondaryProfileFailure(profile, previousState, nowMilliseconds);
            return;
        }

        secondaryFailures.remove(hostId);
        preferences.recordOperationsProfileWatchState(hostId, result.state, nowMilliseconds);
        if (OperationsWatchHistory.STATE_DIRECT_MONITOR_UNAVAILABLE.equals(result.state)) {
            Log.i(LOG_TAG, "operations_watch_secondary_summary_unavailable");
            return;
        }
        String previousAttentionKey = OperationsWatchHistory.previousAttentionKey(
                profile.watchHistory, nowMilliseconds);
        OperationsMonitorEvidenceRevision.Evidence previousEvidence =
                preferences.getOperationsWatchEvidence(
                hostId, previousAttentionKey);
        boolean newEvidence = OperationsWatchPolicy.isEvidenceUpdate(
                result.attentionKey,
                previousAttentionKey,
                result.evidence,
                previousEvidence);
        if (OperationsWatchPolicy.shouldPostAttention(
                result.attentionKey,
                previousAttentionKey,
                result.evidence,
                previousEvidence)) {
            postAttentionNotification(
                    hostId,
                    preferences.getOperationsProfileLabel(hostId),
                    result.attentionKey,
                    newEvidence);
        } else if (result.attentionKey.isEmpty()) {
            clearAttentionNotification(hostId);
        }
        preferences.saveOperationsWatchEvidence(
                hostId, result.attentionKey, result.evidence);
        Log.i(LOG_TAG, "operations_watch_secondary_checked");
    }

    private void completeSecondaryProfileFailure(
            OperationsProfileRegistry.Profile profile,
            String previousState,
            long nowMilliseconds) {
        long nowElapsedMilliseconds = SystemClock.elapsedRealtime();
        SecondaryFailure failure = secondaryFailures.get(profile.hostId);
        if (failure == null || !profile.pairingRevision.equals(failure.pairingRevision)) {
            failure = new SecondaryFailure(profile.pairingRevision, nowElapsedMilliseconds);
            secondaryFailures.put(profile.hostId, failure);
        } else {
            failure.consecutiveFailures++;
        }
        if (!OperationsWatchPolicy.shouldConfirmOffline(
                failure.consecutiveFailures,
                failure.firstFailureAtElapsedMilliseconds,
                nowElapsedMilliseconds)) {
            Log.w(LOG_TAG, "operations_watch_secondary_fluctuation");
            return;
        }

        secondaryFailures.remove(profile.hostId);
        boolean offlineJustConfirmed = !OperationsWatchHistory.STATE_OFFLINE.equals(previousState);
        preferences.saveOperationsWatchEvidence(
                profile.hostId,
                "",
                OperationsMonitorEvidenceRevision.Evidence.EMPTY);
        preferences.recordOperationsProfileWatchState(
                profile.hostId, OperationsWatchHistory.STATE_OFFLINE, nowMilliseconds);
        if (OperationsWatchPolicy.shouldPostOffline(
                OperationsWatchHistory.isOnlineState(previousState),
                offlineJustConfirmed,
                OperationsWatchHistory.attentionKey(previousState))) {
            postAttentionNotification(
                    profile.hostId,
                    preferences.getOperationsProfileLabel(profile.hostId),
                    OperationsWatchPolicy.ATTENTION_OFFLINE,
                    false);
        }
        Log.w(LOG_TAG, "operations_watch_secondary_offline");
    }

    private OperationsProfileRegistry.Profile findUsableProfile(String hostId) {
        for (OperationsProfileRegistry.Profile profile : preferences.getOperationsProfiles()) {
            if (profile.hostId.equals(hostId) && !profile.revoked) {
                return profile;
            }
        }
        return null;
    }

    static boolean matchesCheckedPairing(OperationsProfileRegistry.Profile checked,
            OperationsProfileRegistry.Profile current) {
        return current != null && !current.revoked && checked.hostId.equals(current.hostId)
                && checked.pairingRevision.equals(current.pairingRevision);
    }

    private static final class SecondaryFailure {
        final String pairingRevision;
        final long firstFailureAtElapsedMilliseconds;
        int consecutiveFailures = 1;

        SecondaryFailure(String pairingRevision, long firstFailureAtElapsedMilliseconds) {
            this.pairingRevision = pairingRevision;
            this.firstFailureAtElapsedMilliseconds = firstFailureAtElapsedMilliseconds;
        }
    }

    private static final class RelayCheck {
        final boolean hostFresh;
        final String status;
        final String attentionKey;
        final OperationsMonitorEvidenceRevision.Evidence evidence;

        RelayCheck(
                boolean hostFresh,
                String status,
                String attentionKey,
                OperationsMonitorEvidenceRevision.Evidence evidence) {
            this.hostFresh = hostFresh;
            this.status = status;
            this.attentionKey = attentionKey;
            this.evidence = evidence;
        }
    }

    private OperationsApiClient getClient(OperationsProfileRegistry.Profile profile, String deviceId)
            throws Exception {
        String profileKey = profile.hostId + "\n" + profile.pairingRevision + "\n" + deviceId;
        if (client == null || !profileKey.equals(clientProfileKey)) {
            client = new OperationsApiClient(
                    profile.endpoint, profile.certificatePin, deviceId,
                    new OperationsDeviceIdentity(profile.hostId));
            clientProfileKey = profileKey;
        }
        return client;
    }

    private OperationsRelayApiClient getRelayClient(
            OperationsProfileRegistry.Profile profile, String deviceId) throws Exception {
        String profileKey = profile.hostId + "\n" + profile.pairingRevision + "\n" + deviceId;
        if (relayClient == null || !profileKey.equals(relayClientProfileKey)) {
            relayClient = new OperationsRelayApiClient(
                    profile.hostId, deviceId, profile.certificatePin,
                    new OperationsDeviceIdentity(profile.hostId));
            relayClientProfileKey = profileKey;
        }
        return relayClient;
    }

    private void completeSuccessfulCheck(OperationsProfileRegistry.Profile profile, JSONObject monitor) {
        if (!monitoring) {
            return;
        }
        checkInFlight = false;
        boolean reconnected = offlineConfirmed;
        boolean firstOrRecoveredCheck = !hasCompletedCheck
                || consecutiveFailures > 0
                || offlineConfirmed;
        hasCompletedCheck = true;
        consecutiveFailures = 0;
        firstFailureAtElapsedMilliseconds = 0L;
        offlineConfirmed = false;
        if (firstOrRecoveredCheck) {
            Log.i(LOG_TAG, "operations_watch_online");
        }
        String hostId = profile.hostId;
        long nowMilliseconds = System.currentTimeMillis();
        if (monitor == null) {
            String state = OperationsWatchHistory.STATE_DIRECT_MONITOR_UNAVAILABLE;
            preferences.recordOperationsProfileWatchState(hostId, state, nowMilliseconds);
            updateNotification(OperationsWatchPolicy.successfulCheckNotification(
                    OperationsWatchHistory.label(state), reconnected), true);
            scheduleNext(OperationsWatchPolicy.HEALTHY_CHECK_MILLISECONDS);
            return;
        }

        String attentionKey = OperationsMonitorClassifier.attentionKey(monitor);
        OperationsMonitorEvidenceRevision.Evidence evidence =
                OperationsMonitorClassifier.evidence(monitor, attentionKey);
        String previousAttentionKey = OperationsWatchHistory.previousAttentionKey(
                profile.watchHistory, nowMilliseconds);
        OperationsMonitorEvidenceRevision.Evidence previousEvidence =
                preferences.getOperationsWatchEvidence(hostId, previousAttentionKey);
        preferences.recordOperationsProfileWatchState(
                hostId,
                attentionKey.isEmpty()
                        ? OperationsWatchHistory.STATE_ONLINE
                        : OperationsWatchHistory.attentionState(attentionKey),
                nowMilliseconds);
        updateNotification(OperationsWatchPolicy.successfulCheckNotification(
                OperationsMonitorClassifier.status(monitor), reconnected), true);
        boolean newEvidence = OperationsWatchPolicy.isEvidenceUpdate(
                attentionKey, previousAttentionKey, evidence, previousEvidence);
        if (OperationsWatchPolicy.shouldPostAttention(
                attentionKey, previousAttentionKey, evidence, previousEvidence)) {
            postAttentionNotification(
                    hostId,
                    preferences.getOperationsProfileLabel(hostId),
                    attentionKey,
                    newEvidence);
        } else if (attentionKey.isEmpty()) {
            clearAttentionNotification(hostId);
        }
        preferences.saveOperationsWatchEvidence(hostId, attentionKey, evidence);
        scheduleNext(OperationsWatchPolicy.HEALTHY_CHECK_MILLISECONDS);
    }

    private void completeRemoteCheck(OperationsProfileRegistry.Profile profile, RelayCheck check) {
        if (!monitoring) {
            return;
        }
        checkInFlight = false;
        boolean reconnected = offlineConfirmed;
        hasCompletedCheck = true;
        consecutiveFailures = 0;
        firstFailureAtElapsedMilliseconds = 0L;
        offlineConfirmed = false;
        String attentionKey = check.hostFresh ? check.attentionKey : "";
        OperationsMonitorEvidenceRevision.Evidence evidence = check.hostFresh
                ? check.evidence : OperationsMonitorEvidenceRevision.Evidence.EMPTY;
        String relayState = !attentionKey.isEmpty()
                ? OperationsWatchHistory.attentionState(attentionKey)
                : check.hostFresh
                        ? OperationsWatchHistory.STATE_REMOTE_ONLINE
                        : OperationsWatchHistory.STATE_REMOTE_WAITING;
        String hostId = profile.hostId;
        long nowMilliseconds = System.currentTimeMillis();
        String previousAttentionKey = OperationsWatchHistory.previousAttentionKey(
                profile.watchHistory, nowMilliseconds);
        OperationsMonitorEvidenceRevision.Evidence previousEvidence =
                preferences.getOperationsWatchEvidence(hostId, previousAttentionKey);
        preferences.recordOperationsProfileWatchState(
                hostId, relayState, nowMilliseconds);
        String status = check.hostFresh
                ? check.status.isEmpty()
                        ? "固定中继可达 · 已收到近期电脑签名"
                        : "固定中继 · " + check.status
                : "固定中继可达 · 等待电脑更新";
        updateNotification((reconnected && check.hostFresh ? "连接已恢复 · " : "")
                + status + " · 刚刚检查", true);
        boolean newEvidence = OperationsWatchPolicy.isEvidenceUpdate(
                attentionKey, previousAttentionKey, evidence, previousEvidence);
        if (OperationsWatchPolicy.shouldPostAttention(
                attentionKey, previousAttentionKey, evidence, previousEvidence)) {
            postAttentionNotification(
                    hostId,
                    preferences.getOperationsProfileLabel(hostId),
                    attentionKey,
                    newEvidence);
        } else if (attentionKey.isEmpty()) {
            clearAttentionNotification(hostId);
        }
        preferences.saveOperationsWatchEvidence(hostId, attentionKey, evidence);
        Log.i(LOG_TAG, check.hostFresh
                ? "operations_watch_remote_online"
                : "operations_watch_remote_waiting");
        scheduleNext(OperationsWatchPolicy.HEALTHY_CHECK_MILLISECONDS);
    }

    private void completeRevokedCheck(OperationsProfileRegistry.Profile profile) {
        checkInFlight = false;
        String hostId = profile.hostId;
        String revokedLabel = preferences.getOperationsProfileLabel(hostId);
        if (!preferences.markOperationsProfileRevoked(hostId, profile.pairingRevision)) {
            scheduleNext(0L);
            return;
        }
        clearRemoteWindowSnapshotSecrets(hostId);
        preferences.saveOperationsWatchEvidence(
                hostId, "", OperationsMonitorEvidenceRevision.Evidence.EMPTY);
        preferences.recordOperationsProfileWatchState(
                hostId, OperationsWatchHistory.STATE_REVOKED, System.currentTimeMillis());
        Log.w(LOG_TAG, "operations_watch_pairing_revoked");
        clearAttentionNotification(hostId);
        if (preferences.hasOperationsProfile()) {
            continueWithSelectedProfileAfterRevocation();
            return;
        }
        updateNotificationForTarget("配对授权已失效 · 请打开应用处理", false, revokedLabel);
        detachNotificationAndStop();
    }

    private void completeFailedCheck(OperationsProfileRegistry.Profile profile) {
        if (!monitoring) {
            return;
        }
        checkInFlight = false;
        String hostId = profile.hostId;
        long nowMilliseconds = System.currentTimeMillis();
        long nowElapsedMilliseconds = SystemClock.elapsedRealtime();
        hasCompletedCheck = true;
        if (consecutiveFailures == 0) {
            firstFailureAtElapsedMilliseconds = nowElapsedMilliseconds;
        }
        consecutiveFailures++;
        long retryDelay = OperationsWatchPolicy.retryDelayMilliseconds(consecutiveFailures);
        boolean confirmOffline = offlineConfirmed
                || OperationsWatchPolicy.shouldConfirmOffline(
                consecutiveFailures,
                firstFailureAtElapsedMilliseconds,
                nowElapsedMilliseconds);
        boolean offlineJustConfirmed = confirmOffline && !offlineConfirmed;
        String previousState = OperationsBackgroundFleetPolicy.latestState(
                profile.watchHistory, nowMilliseconds);
        boolean previousStateOnline = OperationsWatchHistory.isOnlineState(previousState);
        boolean notifyOffline = OperationsWatchPolicy.shouldPostOffline(
                previousStateOnline,
                offlineJustConfirmed,
                OperationsWatchHistory.attentionKey(previousState));
        if (consecutiveFailures == 1 || offlineJustConfirmed) {
            Log.w(LOG_TAG, "operations_watch_offline retry_seconds=" + (retryDelay / 1000L));
        }
        if (confirmOffline) {
            preferences.recordOperationsProfileWatchState(
                    hostId, OperationsWatchHistory.STATE_OFFLINE,
                    nowMilliseconds);
            preferences.saveOperationsWatchEvidence(
                    hostId,
                    "",
                    OperationsMonitorEvidenceRevision.Evidence.EMPTY);
            offlineConfirmed = true;
        }
        updateNotification((confirmOffline ? "连接中断" : "连接波动 · 正在确认")
                + " · " + (retryDelay / 1000L) + " 秒后重试", true);
        if (notifyOffline) {
            postAttentionNotification(
                    hostId,
                    preferences.getOperationsProfileLabel(hostId),
                    OperationsWatchPolicy.ATTENTION_OFFLINE,
                    false);
        }
        client = null;
        clientProfileKey = "";
        relayClient = null;
        relayClientProfileKey = "";
        scheduleNext(retryDelay);
    }

    private void clearRemoteWindowSnapshotSecrets(String hostId) {
        if (OperationsRelayPolicy.isSafeIdentifier(hostId)) {
            try {
                new OperationsE2eIdentity(hostId).delete();
            } catch (Exception ignored) {
            }
        }
        File directory = new File(getCacheDir(), "diagnostic-share");
        File[] files = directory.listFiles((parent, name) ->
                name.startsWith("ColorVision-remote-window-snapshot-")
                        && name.endsWith(".jpg"));
        if (files != null) {
            for (File file : files) {
                file.delete();
            }
        }
    }

    private void scheduleNext(long delayMilliseconds) {
        handler.removeCallbacks(scheduledCheck);
        if (!monitoring) {
            return;
        }
        if (checkAgainAfterCurrent) {
            checkAgainAfterCurrent = false;
            handler.post(scheduledCheck);
        } else {
            handler.postDelayed(scheduledCheck, delayMilliseconds);
        }
    }

    private void startInForeground(String status) {
        int serviceType = Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q
                ? ServiceInfo.FOREGROUND_SERVICE_TYPE_CONNECTED_DEVICE
                : 0;
        ServiceCompat.startForeground(
                this,
                NOTIFICATION_ID,
                buildNotification(status, true),
                serviceType);
    }

    private void updateNotification(String status, boolean ongoing) {
        NotificationManager manager = getSystemService(NotificationManager.class);
        if (manager != null) {
            manager.notify(NOTIFICATION_ID, buildNotification(status, ongoing));
        }
    }

    private void updateNotificationForTarget(
            String status, boolean ongoing, String targetLabel) {
        NotificationManager manager = getSystemService(NotificationManager.class);
        if (manager != null) {
            manager.notify(NOTIFICATION_ID,
                    buildNotification(status, ongoing, targetLabel));
        }
    }

    private Notification buildNotification(String status, boolean ongoing) {
        return buildNotification(
                status, ongoing, preferences.getActiveOperationsProfileLabel());
    }

    private Notification buildNotification(
            String status, boolean ongoing, String targetLabel) {
        String watchState = preferences.getOperationsWatchState();
        String destination = OperationsWatchPolicy.watchStateDestination(
                watchState,
                preferences.getActiveOperationsWatchCheckedAt(),
                System.currentTimeMillis());
        PendingIntent contentIntent = destination.isEmpty()
                ? createOperationsPendingIntent(0, "")
                : createOperationsPendingIntent(
                        0,
                        destination,
                        preferences.getOperationsHostId(),
                        OperationsWatchHistory.attentionKey(watchState));
        NotificationCompat.Builder builder = new NotificationCompat.Builder(this, NOTIFICATION_CHANNEL_ID)
                .setSmallIcon(R.drawable.ic_devices_24)
                .setContentTitle(OperationsTargetPolicy.watchNotificationTitle(
                        targetLabel, preferences.getUsableOperationsProfileCount()))
                .setContentText(status)
                .setStyle(new NotificationCompat.BigTextStyle().bigText(status))
                .setContentIntent(contentIntent)
                .setCategory(NotificationCompat.CATEGORY_SERVICE)
                .setVisibility(NotificationCompat.VISIBILITY_PRIVATE)
                .setOnlyAlertOnce(true)
                .setOngoing(ongoing)
                .setShowWhen(true)
                .setWhen(System.currentTimeMillis())
                .setPriority(NotificationCompat.PRIORITY_LOW);
        if (ongoing) {
            builder.addAction(
                    R.drawable.ic_refresh_24,
                    getString(R.string.operations_watch_check_now_action),
                    createCheckNowPendingIntent());
        }

        return builder.build();
    }

    private void continueWithSelectedProfileAfterRevocation() {
        checkGeneration++;
        checkAgainAfterCurrent = false;
        client = null;
        clientProfileKey = "";
        relayClient = null;
        relayClientProfileKey = "";
        updateNotification("上一台电脑授权失效 · 正在连接当前电脑", true);
        handler.removeCallbacks(scheduledCheck);
        handler.post(scheduledCheck);
    }

    private void resetCheckHistory(String watchHistory) {
        consecutiveFailures = 0;
        firstFailureAtElapsedMilliseconds = 0L;
        String persistedState = OperationsBackgroundFleetPolicy.latestState(
                watchHistory, System.currentTimeMillis());
        hasCompletedCheck = !persistedState.isEmpty();
        offlineConfirmed = OperationsWatchHistory.STATE_OFFLINE.equals(persistedState);
    }

    private void postAttentionNotification(
            String hostId,
            String targetLabel,
            String attentionKey,
            boolean newEvidence) {
        if (!preferences.isOperationsProfileAttentionNotificationsEnabled(hostId)) {
            clearAttentionNotification(hostId);
            return;
        }
        String message = OperationsWatchPolicy.attentionMessage(attentionKey, newEvidence);
        if (message.isEmpty()) {
            return;
        }
        Notification notification = new NotificationCompat.Builder(this, ATTENTION_CHANNEL_ID)
                .setSmallIcon(R.drawable.ic_devices_24)
                .setContentTitle(OperationsTargetPolicy.attentionNotificationTitle(
                        targetLabel))
                .setContentText(message)
                .setStyle(new NotificationCompat.BigTextStyle().bigText(message))
                .setContentIntent(createOperationsPendingIntent(
                        1,
                        OperationsWatchPolicy.attentionDestination(attentionKey),
                        hostId,
                        attentionKey))
                .setCategory(NotificationCompat.CATEGORY_ERROR)
                .setVisibility(NotificationCompat.VISIBILITY_PRIVATE)
                .setAutoCancel(true)
                .setOnlyAlertOnce(false)
                .setPriority(NotificationCompat.PRIORITY_DEFAULT)
                .build();
        NotificationManager manager = getSystemService(NotificationManager.class);
        if (manager != null) {
            if (hostId.equals(preferences.getOperationsHostId())) {
                manager.cancel(LEGACY_ATTENTION_NOTIFICATION_ID);
            }
            manager.notify(
                    OperationsBackgroundFleetPolicy.attentionNotificationTag(hostId),
                    ATTENTION_NOTIFICATION_ID,
                    notification);
            Log.w(LOG_TAG, "operations_watch_attention state=" + attentionKey);
        }
    }

    private void clearAttentionNotification(String hostId) {
        dismissAttentionNotification(this, hostId);
    }

    private PendingIntent createOperationsPendingIntent(int requestCode, String destination) {
        return createOperationsPendingIntent(requestCode, destination, "");
    }

    private PendingIntent createOperationsPendingIntent(
            int requestCode, String destination, String hostId) {
        return createOperationsPendingIntent(requestCode, destination, hostId, "");
    }

    private PendingIntent createOperationsPendingIntent(
            int requestCode,
            String destination,
            String hostId,
            String attentionFocus) {
        Intent openIntent = new Intent(this, OperationsActivity.class)
                .addFlags(Intent.FLAG_ACTIVITY_CLEAR_TOP | Intent.FLAG_ACTIVITY_SINGLE_TOP);
        if (OperationsRelayPolicy.isSafeIdentifier(hostId)) {
            openIntent.putExtra(OperationsActivity.EXTRA_SELECT_HOST_ID, hostId);
            openIntent.setData(Uri.parse(
                    "colorvision://operations/attention/" + Uri.encode(hostId)));
        }
        String safeDestination = OperationsWatchPolicy.normalizeDestination(destination);
        if (!safeDestination.isEmpty()) {
            openIntent.putExtra(OperationsActivity.EXTRA_OPEN_DESTINATION, safeDestination);
        }
        String safeAttentionFocus = OperationsAttentionFocus.normalize(attentionFocus);
        if (!safeAttentionFocus.isEmpty()
                && OperationsWatchPolicy.DESTINATION_TRIAGE.equals(safeDestination)) {
            openIntent.putExtra(
                    OperationsActivity.EXTRA_ATTENTION_FOCUS, safeAttentionFocus);
        }
        return PendingIntent.getActivity(
                this,
                requestCode,
                openIntent,
                PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE);
    }

    private PendingIntent createCheckNowPendingIntent() {
        Intent checkIntent = new Intent(this, OperationsWatchService.class)
                .setAction(ACTION_CHECK_NOW);
        return PendingIntent.getService(
                this,
                CHECK_NOW_REQUEST_CODE,
                checkIntent,
                PendingIntent.FLAG_UPDATE_CURRENT | PendingIntent.FLAG_IMMUTABLE);
    }

    private static void createNotificationChannels(Context context) {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.O) {
            return;
        }
        NotificationChannel watchChannel = new NotificationChannel(
                NOTIFICATION_CHANNEL_ID,
                "ColorVision 运维守护",
                NotificationManager.IMPORTANCE_LOW);
        watchChannel.setDescription("显示已配对 ColorVision 主机的后台连接状态");
        watchChannel.setLockscreenVisibility(Notification.VISIBILITY_PRIVATE);
        NotificationChannel attentionChannel = new NotificationChannel(
                ATTENTION_CHANNEL_ID,
                "ColorVision 运维提醒",
                NotificationManager.IMPORTANCE_DEFAULT);
        attentionChannel.setDescription("各台电脑出现异常或同类新脱敏证据时分别提醒");
        attentionChannel.setLockscreenVisibility(Notification.VISIBILITY_PRIVATE);
        NotificationManager manager = context.getSystemService(NotificationManager.class);
        if (manager != null) {
            manager.createNotificationChannel(watchChannel);
            manager.createNotificationChannel(attentionChannel);
        }
    }

    private void stopMonitoring(boolean removeNotification) {
        monitoring = false;
        checkGeneration++;
        handler.removeCallbacks(scheduledCheck);
        stopForegroundCompat(removeNotification);
        stopSelf();
    }

    private void detachNotificationAndStop() {
        monitoring = false;
        checkGeneration++;
        handler.removeCallbacks(scheduledCheck);
        stopForegroundCompat(false);
        stopSelf();
    }

    @SuppressWarnings("deprecation")
    private void stopForegroundCompat(boolean removeNotification) {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.N) {
            stopForeground(removeNotification ? STOP_FOREGROUND_REMOVE : STOP_FOREGROUND_DETACH);
        } else {
            stopForeground(removeNotification);
        }
    }
}
