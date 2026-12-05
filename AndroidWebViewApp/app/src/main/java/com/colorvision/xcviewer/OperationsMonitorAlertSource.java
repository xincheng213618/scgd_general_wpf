package com.colorvision.xcviewer;

import org.json.JSONException;
import org.json.JSONObject;

import java.util.concurrent.atomic.AtomicReference;

/** Keeps the sanitized alert-source fallback bound to the direct client that read it. */
final class OperationsMonitorAlertSource {
    private final AtomicReference<Cache> cached = new AtomicReference<>(Cache.empty());

    void clear() {
        cached.set(Cache.empty());
    }

    void enrich(JSONObject snapshot, boolean allowDetailFallback, OperationsApiClient requestClient) {
        JSONObject alerts = snapshot == null ? null : snapshot.optJSONObject("alerts");
        if (alerts == null) {
            return;
        }
        Cache before = cached.get();
        boolean sameClient = before.client == requestClient;
        int warnings = alerts.optInt("warningCount", 0);
        int errors = alerts.optInt("errorCount", 0);
        int critical = alerts.optInt("criticalCount", 0);
        if (warnings + errors + critical <= 0) {
            if (sameClient) {
                cached.compareAndSet(before, Cache.empty());
            }
            return;
        }
        String signature = critical + "|" + errors + "|" + warnings;
        String source = OperationsAlertPresentation.safeSource(alerts.optString("primarySource", ""));
        if (source.isEmpty() && sameClient && signature.equals(before.signature)) {
            source = before.source;
        }
        if (source.isEmpty() && allowDetailFallback && requestClient != null) {
            try {
                source = OperationsAlertPresentation.primarySourceFromDetails(
                        alerts, requestClient.get("/ops/v1/alerts"));
            } catch (Exception ignored) {
                source = "";
            }
        }
        if (!source.isEmpty()) {
            try {
                alerts.put("primarySource", source);
                cached.compareAndSet(before, new Cache(requestClient, signature, source));
            } catch (JSONException ignored) {
                cached.compareAndSet(before, Cache.empty());
            }
        } else if (sameClient && !signature.equals(before.signature)) {
            cached.compareAndSet(before, Cache.empty());
        }
    }

    private static final class Cache {
        final OperationsApiClient client;
        final String signature;
        final String source;

        Cache(OperationsApiClient client, String signature, String source) {
            this.client = client;
            this.signature = signature;
            this.source = source;
        }

        static Cache empty() {
            return new Cache(null, "", "");
        }
    }
}
