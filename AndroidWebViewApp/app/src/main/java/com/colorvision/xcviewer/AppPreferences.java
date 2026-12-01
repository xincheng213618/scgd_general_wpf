package com.colorvision.xcviewer;

import android.content.Context;
import android.content.Intent;
import android.content.SharedPreferences;
import android.net.Uri;

import java.util.List;
import java.util.Map;

final class AppPreferences {
    static final String THEME_SYSTEM = "system";
    static final String THEME_LIGHT = "light";
    static final String THEME_DARK = "dark";

    private static final String PREFS_NAME = "colorvision_mobile";
    private static final String KEY_LEGACY_LAN_URL = "lan_url";
    private static final String KEY_THEME_MODE = "theme_mode";
    private static final String KEY_START_TAB = "start_tab";
    private static final String KEY_LEGACY_AUDIO_URI = "audio_uri";
    private static final String KEY_LEGACY_AUDIO_TITLE = "audio_title";
    private static final String KEY_CAMERA_PERMISSION_BLOCKED = "camera_permission_blocked";
    private static final String KEY_NOTIFICATION_PERMISSION_BLOCKED =
            "notification_runtime_request_blocked";
    private static final String KEY_DEVICE_ID = "operations_device_id";
    private static final String KEY_OPERATIONS_PROFILES = "operations_profiles_v1";
    private static final String KEY_PENDING_OPERATIONS_PAIRING = "operations_pending_pairing_v1";
    private static final String KEY_OPERATIONS_ENDPOINT = "operations_endpoint";
    private static final String KEY_OPERATIONS_PIN = "operations_certificate_pin";
    private static final String KEY_OPERATIONS_HOST_ID = "operations_host_id";
    private static final String KEY_OPERATIONS_CONNECTION_PREFERENCE =
            "operations_connection_preference";
    private static final String KEY_OPERATIONS_PROFILE_REVOKED = "operations_profile_revoked";
    private static final String KEY_OPERATIONS_WATCH_USER_ENABLED =
            "operations_watch_user_enabled_v2";
    private static final String KEY_LEGACY_OPERATIONS_WATCH_ENABLED = "operations_watch_enabled";
    private static final String KEY_LEGACY_OPERATIONS_WATCH_STATE = "operations_watch_state";
    private static final String KEY_OPERATIONS_WATCH_HISTORY = "operations_watch_history";
    private static final String KEY_OPERATIONS_RELAY_TASK_ID = "operations_relay_task_id";
    private static final String KEY_OPERATIONS_RELAY_TASK_CAPABILITY = "operations_relay_task_capability";
    private static final String KEY_OPERATIONS_RELAY_TASK_IDEMPOTENCY = "operations_relay_task_idempotency";
    private static final String KEY_OPERATIONS_TOOLBOX_RECENTS =
            "operations_toolbox_recents_v1";
    private static final String KEY_OPERATIONS_TRIAGE_ACKNOWLEDGEMENTS =
            "operations_triage_acknowledgements_v1";
    private static final String KEY_OPERATIONS_REMOTE_PROBLEM_ACKNOWLEDGEMENTS =
            "operations_remote_problem_acknowledgements_v1";
    private static final String KEY_OPERATIONS_WATCH_EVIDENCE =
            "operations_watch_evidence_v1";
    private static final Object OPERATIONS_PROFILE_LOCK = new Object();

    private final SharedPreferences preferences;

    AppPreferences(Context context) {
        preferences = context.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE);
        migrateOperationsProfiles();
        clearLegacyAudioAccess(context);
        if (preferences.contains(KEY_LEGACY_LAN_URL)
                || preferences.contains(KEY_LEGACY_OPERATIONS_WATCH_ENABLED)
                || preferences.contains(KEY_LEGACY_OPERATIONS_WATCH_STATE)) {
            preferences.edit()
                    .remove(KEY_LEGACY_LAN_URL)
                    .remove(KEY_LEGACY_OPERATIONS_WATCH_ENABLED)
                    .remove(KEY_LEGACY_OPERATIONS_WATCH_STATE)
                    .apply();
        }
    }

    String getThemeMode() {
        return preferences.getString(KEY_THEME_MODE, THEME_SYSTEM);
    }

    String getThemeModeLabel() {
        String mode = getThemeMode();
        if (THEME_LIGHT.equals(mode)) {
            return "浅色";
        }
        if (THEME_DARK.equals(mode)) {
            return "深色";
        }
        return "跟随系统";
    }

    void saveThemeMode(String mode, int startTab) {
        preferences.edit()
                .putString(KEY_THEME_MODE, mode)
                .putInt(KEY_START_TAB, startTab)
                .apply();
    }

    int consumeStartTab(int defaultTab) {
        int startTab = preferences.getInt(KEY_START_TAB, defaultTab);
        preferences.edit().remove(KEY_START_TAB).apply();
        return startTab;
    }

    boolean isCameraPermissionBlocked() {
        return preferences.getBoolean(KEY_CAMERA_PERMISSION_BLOCKED, false);
    }

    void saveCameraPermissionBlocked(boolean blocked) {
        preferences.edit().putBoolean(KEY_CAMERA_PERMISSION_BLOCKED, blocked).apply();
    }

    boolean isNotificationPermissionBlocked() {
        return preferences.getBoolean(KEY_NOTIFICATION_PERMISSION_BLOCKED, false);
    }

    void saveNotificationPermissionBlocked(boolean blocked) {
        preferences.edit().putBoolean(KEY_NOTIFICATION_PERMISSION_BLOCKED, blocked).apply();
    }

    boolean isOperationsWatchUserEnabled() {
        return preferences.getBoolean(KEY_OPERATIONS_WATCH_USER_ENABLED, true);
    }

    void saveOperationsWatchUserEnabled(boolean enabled) {
        preferences.edit().putBoolean(KEY_OPERATIONS_WATCH_USER_ENABLED, enabled).apply();
    }

    private void clearLegacyAudioAccess(Context context) {
        String value = preferences.getString(KEY_LEGACY_AUDIO_URI, "");
        if (value != null && !value.isEmpty()) {
            try {
                context.getContentResolver().releasePersistableUriPermission(
                        Uri.parse(value), Intent.FLAG_GRANT_READ_URI_PERMISSION);
            } catch (Exception ignored) {
            }
        }
        if (preferences.contains(KEY_LEGACY_AUDIO_URI)
                || preferences.contains(KEY_LEGACY_AUDIO_TITLE)) {
            preferences.edit()
                    .remove(KEY_LEGACY_AUDIO_URI)
                    .remove(KEY_LEGACY_AUDIO_TITLE)
                    .apply();
        }
    }

    String getOrCreateDeviceId() {
        synchronized (OPERATIONS_PROFILE_LOCK) {
            String existing = preferences.getString(KEY_DEVICE_ID, "");
            if (existing != null && !existing.isEmpty()) {
                return existing;
            }
            String created = java.util.UUID.randomUUID().toString().replace("-", "");
            preferences.edit().putString(KEY_DEVICE_ID, created).apply();
            return created;
        }
    }

    boolean beginPendingOperationsPairing(OperationsPendingPairing attempt) {
        synchronized (OPERATIONS_PROFILE_LOCK) {
            if (!attempt.deviceId.equals(getOrCreateDeviceId())) {
                return false;
            }
            OperationsPendingPairing current = readPendingOperationsPairing();
            if (attempt.sameAttempt(current)) {
                return true;
            }
            SharedPreferences.Editor editor = preferences.edit()
                    .putString(KEY_PENDING_OPERATIONS_PAIRING, attempt.serialize());
            return commitPairingEdit(editor, KEY_PENDING_OPERATIONS_PAIRING);
        }
    }

    OperationsPendingPairing getPendingOperationsPairing() {
        synchronized (OPERATIONS_PROFILE_LOCK) {
            return readPendingOperationsPairing();
        }
    }

    boolean isPendingOperationsPairing(OperationsPendingPairing attempt) {
        synchronized (OPERATIONS_PROFILE_LOCK) {
            return attempt != null && attempt.sameAttempt(readPendingOperationsPairing());
        }
    }

    boolean acknowledgePendingOperationsPairing(OperationsPendingPairing attempt) {
        return updatePendingOperationsPairing(attempt,
                current -> current.withState(true, current.paused));
    }

    boolean rejectPendingOperationsPairingClaim(OperationsPendingPairing attempt) {
        return updatePendingOperationsPairing(attempt, OperationsPendingPairing::withClaimRejected);
    }

    boolean setPendingOperationsPairingPaused(OperationsPendingPairing attempt, boolean paused) {
        return updatePendingOperationsPairing(attempt,
                current -> current.withState(current.claimAcknowledged, paused));
    }

    boolean clearPendingOperationsPairing(OperationsPendingPairing attempt) {
        return updatePendingOperationsPairing(attempt, current -> null);
    }

    enum PendingPairingCompletion { SAVED, STALE, LIMIT_REACHED, STORAGE_ERROR }

    PendingPairingCompletion completePendingOperationsPairing(OperationsPendingPairing attempt) {
        synchronized (OPERATIONS_PROFILE_LOCK) {
            OperationsPendingPairing current = readPendingOperationsPairing();
            if (attempt == null || !attempt.sameAttempt(current) || current.paused) {
                return PendingPairingCompletion.STALE;
            }
            OperationsProfileRegistry.State updated;
            try {
                updated = readOperationsProfiles().upsert(
                        current.endpoint, current.certificateSha256, current.hostId);
            } catch (IllegalStateException exception) {
                return PendingPairingCompletion.LIMIT_REACHED;
            }
            SharedPreferences.Editor editor = preferences.edit()
                    .remove(KEY_PENDING_OPERATIONS_PAIRING);
            stageOperationsProfiles(editor, updated);
            stageOperationsWatchEvidence(editor, current.hostId, "",
                    OperationsMonitorEvidenceRevision.Evidence.EMPTY);
            return commitPairingEdit(editor, KEY_PENDING_OPERATIONS_PAIRING,
                    KEY_OPERATIONS_PROFILES, KEY_OPERATIONS_WATCH_EVIDENCE)
                    ? PendingPairingCompletion.SAVED : PendingPairingCompletion.STORAGE_ERROR;
        }
    }

    private boolean updatePendingOperationsPairing(
            OperationsPendingPairing attempt, PendingPairingChange change) {
        synchronized (OPERATIONS_PROFILE_LOCK) {
            OperationsPendingPairing current = readPendingOperationsPairing();
            if (attempt == null || !attempt.sameAttempt(current)) {
                return false;
            }
            OperationsPendingPairing updated = change.update(current);
            if (updated == current) {
                return true;
            }
            SharedPreferences.Editor editor = preferences.edit();
            if (updated == null) {
                editor.remove(KEY_PENDING_OPERATIONS_PAIRING);
            } else {
                editor.putString(KEY_PENDING_OPERATIONS_PAIRING, updated.serialize());
            }
            return commitPairingEdit(editor, KEY_PENDING_OPERATIONS_PAIRING);
        }
    }

    private boolean commitPairingEdit(SharedPreferences.Editor editor, String... keys) {
        String[] previous = new String[keys.length];
        for (int index = 0; index < keys.length; index++) {
            previous[index] = preferences.getString(keys[index], null);
        }
        if (editor.commit()) {
            return true;
        }
        // SharedPreferences changes its in-memory values before saving to disk.
        SharedPreferences.Editor rollback = preferences.edit();
        for (int index = 0; index < keys.length; index++) {
            rollback.putString(keys[index], previous[index]);
        }
        rollback.apply();
        return false;
    }

    private OperationsPendingPairing readPendingOperationsPairing() {
        return OperationsPendingPairing.parse(
                preferences.getString(KEY_PENDING_OPERATIONS_PAIRING, ""));
    }

    private interface PendingPairingChange {
        OperationsPendingPairing update(OperationsPendingPairing current);
    }

    boolean saveOperationsProfile(String endpoint, String certificatePin, String hostId) {
        synchronized (OPERATIONS_PROFILE_LOCK) {
            OperationsProfileRegistry.State state = readOperationsProfiles();
            try {
                writeOperationsProfiles(state.upsert(endpoint, certificatePin, hostId));
                saveOperationsWatchEvidence(
                        hostId, "", OperationsMonitorEvidenceRevision.Evidence.EMPTY);
                return true;
            } catch (IllegalStateException exception) {
                return false;
            }
        }
    }

    String getOperationsEndpoint() {
        OperationsProfileRegistry.Profile profile = activeOperationsProfile();
        return profile == null ? "" : profile.endpoint;
    }

    String getOperationsCertificatePin() {
        OperationsProfileRegistry.Profile profile = activeOperationsProfile();
        return profile == null ? "" : profile.certificatePin;
    }

    String getOperationsHostId() {
        OperationsProfileRegistry.Profile profile = activeOperationsProfile();
        return profile == null ? "" : profile.hostId;
    }

    String getOperationsConnectionPreference() {
        OperationsProfileRegistry.Profile profile = activeOperationsProfile();
        return profile == null ? OperationsConnectionPreference.DIRECT
                : profile.connectionPreference;
    }

    void saveOperationsConnectionPreference(String connectionPreference) {
        synchronized (OPERATIONS_PROFILE_LOCK) {
            writeOperationsProfiles(readOperationsProfiles()
                    .updateConnectionPreference(connectionPreference));
        }
    }

    boolean hasOperationsProfile() {
        OperationsProfileRegistry.Profile profile = activeOperationsProfile();
        return profile != null && !profile.revoked;
    }

    boolean isActiveOperationsProfile(String hostId) {
        OperationsProfileRegistry.Profile profile = activeOperationsProfile();
        return profile != null && !profile.revoked
                && OperationsTargetPolicy.isSameTarget(hostId, profile.hostId);
    }

    Runnable observeOperationsProfiles(Runnable onChanged) {
        SharedPreferences.OnSharedPreferenceChangeListener listener = (source, key) -> {
            if (KEY_OPERATIONS_PROFILES.equals(key)) {
                onChanged.run();
            }
        };
        preferences.registerOnSharedPreferenceChangeListener(listener);
        return () -> preferences.unregisterOnSharedPreferenceChangeListener(listener);
    }

    int getOperationsProfileCount() {
        synchronized (OPERATIONS_PROFILE_LOCK) {
            return readOperationsProfiles().profiles.size();
        }
    }

    int getUsableOperationsProfileCount() {
        synchronized (OPERATIONS_PROFILE_LOCK) {
            return readOperationsProfiles().usableCount();
        }
    }

    int getOperationsAttentionNotificationsEnabledCount() {
        synchronized (OPERATIONS_PROFILE_LOCK) {
            return readOperationsProfiles().attentionNotificationsEnabledCount();
        }
    }

    List<OperationsProfileRegistry.Profile> getOperationsProfiles() {
        synchronized (OPERATIONS_PROFILE_LOCK) {
            return readOperationsProfiles().profiles;
        }
    }

    String getActiveOperationsProfileLabel() {
        synchronized (OPERATIONS_PROFILE_LOCK) {
            return readOperationsProfiles().activeDisplayLabel();
        }
    }

    long getActiveOperationsWatchCheckedAt() {
        OperationsProfileRegistry.Profile profile = activeOperationsProfile();
        return profile == null ? 0L : profile.watchCheckedAt;
    }

    String getOperationsProfileLabel(String hostId) {
        synchronized (OPERATIONS_PROFILE_LOCK) {
            return readOperationsProfiles().displayLabel(hostId);
        }
    }

    boolean selectOperationsProfile(String hostId) {
        return selectOperationsTarget(hostId, null) != TargetSelection.UNAVAILABLE;
    }

    TargetSelection selectOperationsTarget(String hostId, String expectedPairingRevision) {
        synchronized (OPERATIONS_PROFILE_LOCK) {
            OperationsProfileRegistry.State before = readOperationsProfiles();
            String revision = before.pairingRevision(hostId);
            if (revision == null || expectedPairingRevision != null && !expectedPairingRevision.equals(revision)) {
                return TargetSelection.UNAVAILABLE;
            }
            OperationsProfileRegistry.State after = before.select(hostId);
            if (after.activeHostId.equals(before.activeHostId)) {
                return TargetSelection.UNCHANGED;
            }
            writeOperationsProfiles(after);
            return TargetSelection.CHANGED;
        }
    }

    enum TargetSelection { UNCHANGED, CHANGED, UNAVAILABLE }

    void renameOperationsProfile(String hostId, String label) {
        synchronized (OPERATIONS_PROFILE_LOCK) {
            writeOperationsProfiles(readOperationsProfiles().rename(hostId, label));
        }
    }

    boolean isOperationsProfileAttentionNotificationsEnabled(String hostId) {
        synchronized (OPERATIONS_PROFILE_LOCK) {
            for (OperationsProfileRegistry.Profile profile
                    : readOperationsProfiles().profiles) {
                if (profile.hostId.equals(hostId)) {
                    return profile.attentionNotificationsEnabled;
                }
            }
            return false;
        }
    }

    boolean saveOperationsProfileAttentionNotificationsEnabled(
            String hostId, boolean enabled) {
        synchronized (OPERATIONS_PROFILE_LOCK) {
            OperationsProfileRegistry.State before = readOperationsProfiles();
            OperationsProfileRegistry.Profile profile = null;
            for (OperationsProfileRegistry.Profile candidate : before.profiles) {
                if (candidate.hostId.equals(hostId)) {
                    profile = candidate;
                    break;
                }
            }
            if (profile == null || profile.revoked
                    || profile.attentionNotificationsEnabled == enabled) {
                return false;
            }
            writeOperationsProfiles(
                    before.updateAttentionNotificationsEnabled(hostId, enabled));
            return true;
        }
    }

    boolean markOperationsProfileRevoked(String hostId, String expectedPairingRevision) {
        return revokeOperationsTarget(hostId, expectedPairingRevision, null);
    }

    boolean revokeOperationsTarget(String hostId, String expectedPairingRevision, Runnable disposeRelayIdentity) {
        synchronized (OPERATIONS_PROFILE_LOCK) {
            OperationsProfileRegistry.State state = readOperationsProfiles();
            if (expectedPairingRevision == null
                    || !expectedPairingRevision.equals(state.pairingRevision(hostId))) {
                return false;
            }
            writeOperationsProfiles(state.revoke(hostId));
            if (disposeRelayIdentity != null) {
                disposeRelayIdentity.run();
            }
            return true;
        }
    }

    String getOperationsWatchState() {
        List<OperationsWatchHistory.Entry> entries = getOperationsWatchHistory(
                System.currentTimeMillis());
        return entries.isEmpty() ? "" : entries.get(entries.size() - 1).state;
    }

    List<OperationsWatchHistory.Entry> getOperationsWatchHistory(long nowMilliseconds) {
        OperationsProfileRegistry.Profile profile = activeOperationsProfile();
        return OperationsWatchHistory.parse(
                profile == null ? "" : profile.watchHistory, nowMilliseconds);
    }

    boolean recordOperationsProfileWatchState(
            String hostId, String state, long nowMilliseconds) {
        synchronized (OPERATIONS_PROFILE_LOCK) {
            OperationsProfileRegistry.State profiles = readOperationsProfiles();
            OperationsProfileRegistry.Profile profile = null;
            for (OperationsProfileRegistry.Profile candidate : profiles.profiles) {
                if (candidate.hostId.equals(hostId)) {
                    profile = candidate;
                    break;
                }
            }
            if (profile == null) {
                return false;
            }
            String previousHistory = profile.watchHistory;
            OperationsWatchHistory.Transition transition = OperationsWatchHistory.transition(
                    previousHistory, state, nowMilliseconds);
            if (!transition.currentState.isEmpty()
                    && (transition.changed
                    || !transition.serializedHistory.equals(previousHistory)
                    || profile.watchCheckedAt != nowMilliseconds)) {
                writeOperationsProfiles(profiles.updateWatchHistory(
                        hostId, transition.serializedHistory, nowMilliseconds));
            }
            return transition.changed;
        }
    }

    boolean recordOperationsManualFleetCheck(
            String hostId,
            String expectedPairingRevision,
            OperationsProfileMonitorProbe.Result result,
            long nowMilliseconds) {
        synchronized (OPERATIONS_PROFILE_LOCK) {
            if (expectedPairingRevision == null
                    || !expectedPairingRevision.equals(readOperationsProfiles().pairingRevision(hostId))) {
                return false;
            }
            recordOperationsProfileWatchState(hostId, result.state, nowMilliseconds);
            if (!OperationsWatchHistory.STATE_DIRECT_MONITOR_UNAVAILABLE.equals(result.state)) {
                saveOperationsWatchEvidence(hostId, result.attentionKey, result.evidence);
            }
            return true;
        }
    }

    OperationsMonitorEvidenceRevision.Evidence getOperationsWatchEvidence(
            String hostId, String attentionKey) {
        synchronized (OPERATIONS_PROFILE_LOCK) {
            return OperationsWatchEvidenceMemory.evidence(
                    preferences.getString(KEY_OPERATIONS_WATCH_EVIDENCE, ""),
                    hostId,
                    attentionKey);
        }
    }

    void saveOperationsWatchEvidence(
            String hostId,
            String attentionKey,
            OperationsMonitorEvidenceRevision.Evidence evidence) {
        synchronized (OPERATIONS_PROFILE_LOCK) {
            SharedPreferences.Editor editor = preferences.edit();
            stageOperationsWatchEvidence(editor, hostId, attentionKey, evidence);
            editor.apply();
        }
    }

    private void stageOperationsWatchEvidence(
            SharedPreferences.Editor editor, String hostId, String attentionKey,
            OperationsMonitorEvidenceRevision.Evidence evidence) {
        String updated = OperationsWatchEvidenceMemory.update(
                preferences.getString(KEY_OPERATIONS_WATCH_EVIDENCE, ""), hostId, attentionKey, evidence);
        if (updated.isEmpty()) {
            editor.remove(KEY_OPERATIONS_WATCH_EVIDENCE);
        } else {
            editor.putString(KEY_OPERATIONS_WATCH_EVIDENCE, updated);
        }
    }

    String getOperationsPairingRevision(String hostId) {
        synchronized (OPERATIONS_PROFILE_LOCK) {
            return readOperationsProfiles().pairingRevision(hostId);
        }
    }

    String getStoredOperationsPairingRevision(String hostId) {
        synchronized (OPERATIONS_PROFILE_LOCK) {
            return storedPairingRevision(readOperationsProfiles(), hostId);
        }
    }

    private static String storedPairingRevision(OperationsProfileRegistry.State state, String hostId) {
        for (OperationsProfileRegistry.Profile profile : state.profiles) {
            if (profile.hostId.equals(hostId)) {
                return profile.pairingRevision;
            }
        }
        return null;
    }

    boolean isActiveOperationsPairing(String hostId, String pairingRevision) {
        synchronized (OPERATIONS_PROFILE_LOCK) {
            OperationsProfileRegistry.State state = readOperationsProfiles();
            OperationsProfileRegistry.Profile active = state.active();
            return pairingRevision != null && active != null && !active.revoked && active.hostId.equals(hostId)
                    && pairingRevision.equals(state.pairingRevision(hostId));
        }
    }

    boolean saveOperationsRelayTask(
            String hostId, String expectedPairingRevision, String taskId, String capabilityId,
            String idempotencyKey, long submittedAtMilliseconds) {
        synchronized (OPERATIONS_PROFILE_LOCK) {
            OperationsProfileRegistry.State before = readOperationsProfiles();
            OperationsProfileRegistry.State after = before.updateRelayTask(
                    hostId, expectedPairingRevision, taskId, capabilityId,
                    idempotencyKey, submittedAtMilliseconds);
            if (after == before) {
                return false;
            }
            writeOperationsProfiles(after);
            return true;
        }
    }

    OperationsProfileRegistry.RelayTask getOperationsRelayTask(String hostId) {
        synchronized (OPERATIONS_PROFILE_LOCK) {
            return readOperationsProfiles().relayTask(hostId);
        }
    }

    List<String> getRecentOperationsToolboxActions() {
        return OperationsToolboxRecents.parse(
                preferences.getString(KEY_OPERATIONS_TOOLBOX_RECENTS, ""));
    }

    void recordOperationsToolboxAction(String actionId) {
        String current = preferences.getString(KEY_OPERATIONS_TOOLBOX_RECENTS, "");
        preferences.edit().putString(
                KEY_OPERATIONS_TOOLBOX_RECENTS,
                OperationsToolboxRecents.record(current, actionId)).apply();
    }

    void reconcileOperationsTriageAcknowledgements(
            String hostId, Map<String, String> currentRevisions, long nowMilliseconds) {
        saveOperationsTriageAcknowledgements(OperationsTriageAcknowledgements.reconcile(
                getOperationsTriageAcknowledgements(),
                hostId,
                currentRevisions,
                nowMilliseconds));
    }

    boolean isOperationsTriageFindingAcknowledged(
            String hostId, String findingId, String revision, long nowMilliseconds) {
        return OperationsTriageAcknowledgements.contains(
                getOperationsTriageAcknowledgements(),
                hostId,
                findingId,
                revision,
                nowMilliseconds);
    }

    void saveOperationsTriageFindingAcknowledged(
            String hostId,
            String findingId,
            String revision,
            boolean acknowledged,
            long nowMilliseconds) {
        String current = getOperationsTriageAcknowledgements();
        saveOperationsTriageAcknowledgements(acknowledged
                ? OperationsTriageAcknowledgements.acknowledge(
                        current, hostId, findingId, revision, nowMilliseconds)
                : OperationsTriageAcknowledgements.remove(
                        current, hostId, findingId, nowMilliseconds));
    }

    void saveOperationsTriageFindingsAcknowledged(
            String hostId,
            Map<String, String> revisions,
            boolean acknowledged,
            long nowMilliseconds) {
        saveOperationsTriageAcknowledgements(OperationsTriageAcknowledgements.updateAll(
                getOperationsTriageAcknowledgements(),
                hostId,
                revisions,
                acknowledged,
                nowMilliseconds));
    }

    void reconcileOperationsRemoteProblemAcknowledgements(
            String hostId, Map<String, String> currentRevisions, long nowMilliseconds) {
        saveOperationsRemoteProblemAcknowledgements(OperationsTriageAcknowledgements.reconcile(
                getOperationsRemoteProblemAcknowledgements(),
                hostId,
                currentRevisions,
                nowMilliseconds));
    }

    boolean isOperationsRemoteProblemAcknowledged(
            String hostId, String findingId, String revision, long nowMilliseconds) {
        return OperationsTriageAcknowledgements.contains(
                getOperationsRemoteProblemAcknowledgements(),
                hostId,
                findingId,
                revision,
                nowMilliseconds);
    }

    void saveOperationsRemoteProblemAcknowledged(
            String hostId,
            String findingId,
            String revision,
            boolean acknowledged,
            long nowMilliseconds) {
        String current = getOperationsRemoteProblemAcknowledgements();
        saveOperationsRemoteProblemAcknowledgements(acknowledged
                ? OperationsTriageAcknowledgements.acknowledge(
                        current, hostId, findingId, revision, nowMilliseconds)
                : OperationsTriageAcknowledgements.remove(
                        current, hostId, findingId, nowMilliseconds));
    }

    void saveOperationsRemoteProblemsAcknowledged(
            String hostId,
            Map<String, String> revisions,
            boolean acknowledged,
            long nowMilliseconds) {
        saveOperationsRemoteProblemAcknowledgements(OperationsTriageAcknowledgements.updateAll(
                getOperationsRemoteProblemAcknowledgements(),
                hostId,
                revisions,
                acknowledged,
                nowMilliseconds));
    }

    void removeOperationsProfile(String hostId) {
        synchronized (OPERATIONS_PROFILE_LOCK) {
            SharedPreferences.Editor editor = preferences.edit();
            stageOperationsProfileRemoval(editor, readOperationsProfiles(), hostId);
            editor.apply();
        }
    }

    ProfileRemoval removeOperationsProfileIfCurrent(String hostId, String expectedPairingRevision,
            Runnable disposeRemovedIdentity) {
        synchronized (OPERATIONS_PROFILE_LOCK) {
            OperationsProfileRegistry.State before = readOperationsProfiles();
            if (expectedPairingRevision == null || !expectedPairingRevision.equals(storedPairingRevision(before, hostId))) {
                return ProfileRemoval.STALE;
            }
            SharedPreferences.Editor editor = preferences.edit();
            OperationsPendingPairing pending = readPendingOperationsPairing();
            if (pending != null && pending.hostId.equals(hostId)) {
                editor.remove(KEY_PENDING_OPERATIONS_PAIRING);
            }
            stageOperationsProfileRemoval(editor, before, hostId);
            if (!commitPairingEdit(editor, KEY_PENDING_OPERATIONS_PAIRING, KEY_OPERATIONS_PROFILES,
                    KEY_OPERATIONS_TRIAGE_ACKNOWLEDGEMENTS, KEY_OPERATIONS_REMOTE_PROBLEM_ACKNOWLEDGEMENTS,
                    KEY_OPERATIONS_WATCH_EVIDENCE)) {
                return ProfileRemoval.STORAGE_ERROR;
            }
            // A replacement cannot commit against the same host until the old identity has been retired.
            disposeRemovedIdentity.run();
            return ProfileRemoval.REMOVED;
        }
    }

    private void stageOperationsProfileRemoval(
            SharedPreferences.Editor editor, OperationsProfileRegistry.State before, String hostId) {
        long now = System.currentTimeMillis();
        stageOperationsProfiles(editor, before.remove(hostId));
        stageAcknowledgements(editor, KEY_OPERATIONS_TRIAGE_ACKNOWLEDGEMENTS,
                OperationsTriageAcknowledgements.removeHost(getOperationsTriageAcknowledgements(), hostId, now));
        stageAcknowledgements(editor, KEY_OPERATIONS_REMOTE_PROBLEM_ACKNOWLEDGEMENTS,
                OperationsTriageAcknowledgements.removeHost(getOperationsRemoteProblemAcknowledgements(), hostId, now));
        stageOperationsWatchEvidence(editor, hostId, "", OperationsMonitorEvidenceRevision.Evidence.EMPTY);
    }

    enum ProfileRemoval { REMOVED, STALE, STORAGE_ERROR }

    private String getOperationsTriageAcknowledgements() {
        return preferences.getString(KEY_OPERATIONS_TRIAGE_ACKNOWLEDGEMENTS, "");
    }

    private void saveOperationsTriageAcknowledgements(String serialized) {
        SharedPreferences.Editor editor = preferences.edit();
        stageAcknowledgements(editor, KEY_OPERATIONS_TRIAGE_ACKNOWLEDGEMENTS, serialized);
        editor.apply();
    }

    private String getOperationsRemoteProblemAcknowledgements() {
        return preferences.getString(KEY_OPERATIONS_REMOTE_PROBLEM_ACKNOWLEDGEMENTS, "");
    }

    private void saveOperationsRemoteProblemAcknowledgements(String serialized) {
        SharedPreferences.Editor editor = preferences.edit();
        stageAcknowledgements(editor, KEY_OPERATIONS_REMOTE_PROBLEM_ACKNOWLEDGEMENTS, serialized);
        editor.apply();
    }

    private static void stageAcknowledgements(SharedPreferences.Editor editor, String key, String serialized) {
        if (serialized == null || serialized.isEmpty()) {
            editor.remove(key);
        } else {
            editor.putString(key, serialized);
        }
    }

    OperationsProfileRegistry.Profile activeOperationsProfile() {
        synchronized (OPERATIONS_PROFILE_LOCK) {
            return readOperationsProfiles().active();
        }
    }

    private OperationsProfileRegistry.State readOperationsProfiles() {
        return OperationsProfileRegistry.parse(
                preferences.getString(KEY_OPERATIONS_PROFILES, ""));
    }

    private void writeOperationsProfiles(OperationsProfileRegistry.State state) {
        SharedPreferences.Editor editor = preferences.edit();
        stageOperationsProfiles(editor, state);
        removeLegacyOperationsProfile(editor).apply();
    }

    private void stageOperationsProfiles(
            SharedPreferences.Editor editor, OperationsProfileRegistry.State state) {
        if (state.profiles.isEmpty()) {
            editor.remove(KEY_OPERATIONS_PROFILES);
        } else {
            editor.putString(KEY_OPERATIONS_PROFILES, OperationsProfileRegistry.serialize(state));
        }
    }

    private void migrateOperationsProfiles() {
        synchronized (OPERATIONS_PROFILE_LOCK) {
            if (preferences.contains(KEY_OPERATIONS_PROFILES)) {
                return;
            }
            OperationsProfileRegistry.State migrated = OperationsProfileRegistry.fromLegacy(
                    preferences.getString(KEY_OPERATIONS_ENDPOINT, ""),
                    preferences.getString(KEY_OPERATIONS_PIN, ""),
                    preferences.getString(KEY_OPERATIONS_HOST_ID, ""),
                    preferences.getString(KEY_OPERATIONS_CONNECTION_PREFERENCE,
                            OperationsConnectionPreference.DIRECT),
                    preferences.getBoolean(KEY_OPERATIONS_PROFILE_REVOKED, false),
                    preferences.getString(KEY_OPERATIONS_WATCH_HISTORY, ""),
                    preferences.getString(KEY_OPERATIONS_RELAY_TASK_ID, ""),
                    preferences.getString(KEY_OPERATIONS_RELAY_TASK_CAPABILITY, ""),
                    preferences.getString(KEY_OPERATIONS_RELAY_TASK_IDEMPOTENCY, ""));
            if (!migrated.profiles.isEmpty()) {
                writeOperationsProfiles(migrated);
            }
        }
    }

    private static SharedPreferences.Editor removeLegacyOperationsProfile(
            SharedPreferences.Editor editor) {
        return editor
                .remove(KEY_OPERATIONS_ENDPOINT)
                .remove(KEY_OPERATIONS_PIN)
                .remove(KEY_OPERATIONS_HOST_ID)
                .remove(KEY_OPERATIONS_CONNECTION_PREFERENCE)
                .remove(KEY_OPERATIONS_PROFILE_REVOKED)
                .remove(KEY_LEGACY_OPERATIONS_WATCH_ENABLED)
                .remove(KEY_LEGACY_OPERATIONS_WATCH_STATE)
                .remove(KEY_OPERATIONS_WATCH_HISTORY)
                .remove(KEY_OPERATIONS_RELAY_TASK_ID)
                .remove(KEY_OPERATIONS_RELAY_TASK_CAPABILITY)
                .remove(KEY_OPERATIONS_RELAY_TASK_IDEMPOTENCY);
    }

}
