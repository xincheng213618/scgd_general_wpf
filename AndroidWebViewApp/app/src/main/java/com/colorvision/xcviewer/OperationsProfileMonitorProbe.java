package com.colorvision.xcviewer;

import org.json.JSONObject;

final class OperationsProfileMonitorProbe {
    private OperationsProfileMonitorProbe() {
    }

    static Result check(
            OperationsProfileRegistry.Profile profile,
            String deviceId,
            int connectTimeoutMilliseconds,
            int readTimeoutMilliseconds,
            long nowMilliseconds) {
        OperationsDirectMonitorRead direct = new OperationsDirectMonitorRead(path ->
                readDirect(profile, deviceId, connectTimeoutMilliseconds, readTimeoutMilliseconds, path));
        OperationsConnectionProbe.Result connection = OperationsConnectionProbe.run(
                OperationsConnectionPreference.prefersRelay(profile.connectionPreference),
                direct,
                () -> readRelay(profile, deviceId, connectTimeoutMilliseconds, readTimeoutMilliseconds),
                () -> nowMilliseconds);
        switch (connection.channel) {
            case DIRECT:
                return direct.hasMonitor()
                        ? monitorResult(connection.directResponse.optJSONObject("data"),
                                OperationsWatchHistory.STATE_ONLINE)
                        : Result.reachable(OperationsWatchHistory.STATE_DIRECT_MONITOR_UNAVAILABLE,
                                "", OperationsMonitorEvidenceRevision.Evidence.EMPTY);
            case RELAY_FRESH:
            case RELAY_STALE:
                return relayResult(connection.relayResponse,
                        connection.channel == OperationsConnectionProbe.Channel.RELAY_FRESH);
            case REVOKED:
                return Result.revoked();
            default:
                return Result.offline();
        }
    }

    static Result relayResult(JSONObject response, boolean hostFresh) {
        if (!hostFresh) {
            return Result.reachable(OperationsWatchHistory.STATE_REMOTE_WAITING,
                    "", OperationsMonitorEvidenceRevision.Evidence.EMPTY);
        }
        JSONObject host = response.optJSONObject("host");
        JSONObject snapshot = host == null ? null : host.optJSONObject("snapshot");
        JSONObject monitor = snapshot == null ? null : snapshot.optJSONObject("monitor");
        return monitor == null
                ? Result.reachable(OperationsWatchHistory.STATE_REMOTE_MONITOR_UNAVAILABLE,
                        "", OperationsMonitorEvidenceRevision.Evidence.EMPTY)
                : monitorResult(monitor, OperationsWatchHistory.STATE_REMOTE_ONLINE);
    }

    private static JSONObject readDirect(
            OperationsProfileRegistry.Profile profile,
            String deviceId,
            int connectTimeoutMilliseconds,
            int readTimeoutMilliseconds,
            String path) throws Exception {
        OperationsApiClient client = new OperationsApiClient(
                profile.endpoint,
                profile.certificatePin,
                deviceId,
                new OperationsDeviceIdentity(profile.hostId),
                connectTimeoutMilliseconds,
                readTimeoutMilliseconds);
        return client.get(path);
    }

    private static JSONObject readRelay(
            OperationsProfileRegistry.Profile profile,
            String deviceId,
            int connectTimeoutMilliseconds,
            int readTimeoutMilliseconds) throws Exception {
        OperationsRelayApiClient client = new OperationsRelayApiClient(
                profile.hostId,
                deviceId,
                profile.certificatePin,
                new OperationsDeviceIdentity(profile.hostId),
                connectTimeoutMilliseconds,
                readTimeoutMilliseconds);
        return client.getSnapshot();
    }

    private static Result monitorResult(JSONObject monitor, String normalState) {
        String attentionKey = OperationsMonitorClassifier.attentionKey(monitor);
        return new Result(true, false,
                OperationsMonitorClassifier.watchState(monitor, normalState),
                attentionKey,
                OperationsMonitorClassifier.evidence(monitor, attentionKey),
                OperationsMonitorClassifier.status(monitor));
    }

    static final class Result {
        final boolean reachable;
        final boolean revoked;
        final String state;
        final String attentionKey;
        final OperationsMonitorEvidenceRevision.Evidence evidence;
        final String monitorStatus;

        private Result(
                boolean reachable,
                boolean revoked,
                String state,
                String attentionKey,
                OperationsMonitorEvidenceRevision.Evidence evidence,
                String monitorStatus) {
            this.reachable = reachable;
            this.revoked = revoked;
            this.state = state;
            this.attentionKey = attentionKey;
            this.evidence = evidence;
            this.monitorStatus = monitorStatus;
        }

        static Result reachable(
                String state,
                String attentionKey,
                OperationsMonitorEvidenceRevision.Evidence evidence) {
            return new Result(true, false, state, attentionKey, evidence, "");
        }

        static Result offline() {
            return new Result(
                    false,
                    false,
                    OperationsWatchHistory.STATE_OFFLINE,
                    "",
                    OperationsMonitorEvidenceRevision.Evidence.EMPTY, "");
        }

        static Result revoked() {
            return new Result(
                    false,
                    true,
                    OperationsWatchHistory.STATE_REVOKED,
                    "",
                    OperationsMonitorEvidenceRevision.Evidence.EMPTY, "");
        }
    }
}
