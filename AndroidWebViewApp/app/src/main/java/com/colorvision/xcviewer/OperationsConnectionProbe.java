package com.colorvision.xcviewer;

import org.json.JSONObject;

/** Selects a foreground or monitoring channel from pinned direct and verified relay reads. */
final class OperationsConnectionProbe {
    private static final long MAXIMUM_SIGNED_AT_SECONDS = 253_402_300_799L;

    enum Channel {
        DIRECT,
        RELAY_FRESH,
        RELAY_STALE,
        UNAVAILABLE,
        REVOKED
    }

    private OperationsConnectionProbe() {
    }

    static Result run(boolean relayFirst, DirectRead direct, RelayRead relay, Clock clock) {
        RelayReading relayReading = relayFirst ? readRelay(relay, clock) : null;
        if (relayReading != null && relayReading.channel == Channel.RELAY_FRESH) {
            return relayReading.toResult(null);
        }

        Exception directFailure;
        try {
            JSONObject response = direct.read();
            if (response == null || response.optJSONObject("data") == null) {
                throw new IllegalStateException("incomplete_direct_status_response");
            }
            return new Result(Channel.DIRECT, response, null, null,
                    relayReading == null ? null : relayReading.failure);
        } catch (Exception error) {
            if (isDirectRevocation(error)) {
                return new Result(Channel.REVOKED, null, null, error,
                        relayReading == null ? null : relayReading.failure);
            }
            directFailure = error;
        }

        if (relayReading == null) {
            relayReading = readRelay(relay, clock);
        }
        return relayReading.toResult(directFailure);
    }

    private static RelayReading readRelay(RelayRead source, Clock clock) {
        try {
            JSONObject response = source.read();
            JSONObject host = response == null ? null : response.optJSONObject("host");
            long signedAt = host == null ? 0L : host.optLong("signedAt", 0L);
            if (host == null || !(host.opt("hostId") instanceof String)
                    || !OperationsRelayPolicy.isSafeIdentifier(host.optString("hostId", ""))
                    || host.optJSONObject("snapshot") == null
                    || signedAt <= 0 || signedAt > MAXIMUM_SIGNED_AT_SECONDS) {
                throw new IllegalStateException("incomplete_relay_snapshot");
            }
            long nowMilliseconds = clock.now();
            boolean fresh = OperationsRelayPolicy.isHostFresh(signedAt, nowMilliseconds);
            if (!fresh && signedAt > nowMilliseconds / 1_000L) {
                throw new IllegalStateException("relay_snapshot_time_out_of_range");
            }
            return new RelayReading(fresh ? Channel.RELAY_FRESH : Channel.RELAY_STALE, response, null);
        } catch (Exception error) {
            return new RelayReading(Channel.UNAVAILABLE, null, error);
        }
    }

    static boolean isDirectRevocation(Exception error) {
        if (!(error instanceof OperationsApiClient.ResponseException)) {
            return false;
        }
        OperationsApiClient.ResponseException response = (OperationsApiClient.ResponseException) error;
        return response.status == 401 && "unknown_or_revoked_device".equals(response.code);
    }

    interface DirectRead {
        JSONObject read() throws Exception;
    }

    interface RelayRead {
        JSONObject read() throws Exception;
    }

    interface Clock {
        long now();
    }

    static final class Result {
        final Channel channel;
        final JSONObject directResponse;
        final JSONObject relayResponse;
        final Exception directFailure;
        final Exception relayFailure;

        private Result(Channel channel, JSONObject directResponse, JSONObject relayResponse,
                Exception directFailure, Exception relayFailure) {
            this.channel = channel;
            this.directResponse = directResponse;
            this.relayResponse = relayResponse;
            this.directFailure = directFailure;
            this.relayFailure = relayFailure;
        }
    }

    private static final class RelayReading {
        final Channel channel;
        final JSONObject response;
        final Exception failure;

        RelayReading(Channel channel, JSONObject response, Exception failure) {
            this.channel = channel;
            this.response = response;
            this.failure = failure;
        }

        Result toResult(Exception directFailure) {
            return new Result(channel, null, response, directFailure, failure);
        }
    }
}
