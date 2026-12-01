package com.colorvision.xcviewer;

import android.app.Activity;
import android.view.View;
import android.widget.LinearLayout;

import com.google.android.material.snackbar.Snackbar;

import org.json.JSONObject;

final class OperationsCapabilityDetailsView {
    private final Activity activity;
    private final ThemeManager theme;
    private final OperationsActivityLayout layout;
    private final Runnable addReview;

    private OperationsRecentEventsRefreshPresentation.Snapshot recentEvents;
    private OperationsRecentEventsRefreshPresentation.Snapshot comparison;
    private OperationsMessageChannelPresentation.ViewModel messageChannel;
    private OperationsServiceHealthPresentation.ViewModel serviceHealth;

    OperationsCapabilityDetailsView(Activity activity, ThemeManager theme,
            OperationsActivityLayout layout, Runnable addReview) {
        this.activity = activity;
        this.theme = theme;
        this.layout = layout;
        this.addReview = addReview;
    }

    void reset() {
        recentEvents = null;
        comparison = null;
        messageChannel = null;
        serviceHealth = null;
    }

    void compareRecentEventsOnNextRead(boolean compare) {
        comparison = compare ? recentEvents : null;
    }

    OperationsRecentEventsRefreshPresentation.Snapshot recentEvents() {
        return recentEvents;
    }

    OperationsMessageChannelPresentation.ViewModel messageChannel() {
        return messageChannel;
    }

    OperationsServiceHealthPresentation.ViewModel serviceHealth() {
        return serviceHealth;
    }

    void showRecentEvents(JSONObject response, OperationsRecentEventsContent.ActionHandler action) {
        JSONObject payload = payload(response);
        OperationsRecentEventsRefreshPresentation.Snapshot current =
                OperationsRecentEventsRefreshPresentation.capture(payload);
        String feedback = OperationsRecentEventsRefreshPresentation.feedback(comparison, current);
        comparison = null;
        recentEvents = current;
        OperationsRecentEventsPresentation.ViewModel model =
                OperationsRecentEventsPresentation.from(payload, OperationsTimeFormat::shortTime);
        showContent(model.stateLabel,
                OperationsRecentEventsContent.create(activity, theme, model, action), true);
        if (!feedback.isEmpty()) {
            Snackbar.make(layout.snackbarHost, feedback, Snackbar.LENGTH_LONG).show();
        }
    }

    void updateMessageChannel(JSONObject response) {
        messageChannel = OperationsMessageChannelPresentation.from(
                payload(response), OperationsTimeFormat::shortTime);
    }

    void showMessageChannel(boolean recoveryInFlight, Runnable recover) {
        if (messageChannel == null) {
            return;
        }
        String state = recoveryInFlight ? activity.getString(R.string.operations_message_channel_recovering)
                : messageChannel.stateLabel;
        showContent(state, OperationsMessageChannelContent.create(
                activity, theme, messageChannel, recoveryInFlight, recover), true);
    }

    void showServiceHealth(JSONObject response) {
        serviceHealth = OperationsServiceHealthPresentation.from(payload(response), OperationsTimeFormat::shortTime);
        showContent(serviceHealth.stateLabel,
                OperationsServiceHealthContent.create(activity, theme, serviceHealth), true);
    }

    void showFailureEvidence(JSONObject response) {
        OperationsFailureEvidence.Snapshot snapshot = OperationsFailureEvidence.fromLocalPayload(payload(response));
        OperationsFailureEvidencePresentation.ViewModel model = OperationsFailureEvidencePresentation.from(
                snapshot, OperationsTimeFormat.shortTime(snapshot.latestEvidenceAt));
        showContent(model.stateLabel, OperationsFailureEvidenceContent.create(activity, theme, model), true);
    }

    void showPerformance(JSONObject response, boolean signedSnapshot, Runnable openLiveMonitor) {
        OperationsPerformancePresentation.ViewModel model = OperationsPerformancePresentation.from(
                payload(response), OperationsTimeFormat::shortTime, signedSnapshot);
        showContent(model.stateLabel,
                OperationsPerformanceContent.create(activity, theme, model, openLiveMonitor), true);
    }

    void showAudit(JSONObject response) {
        OperationsAuditPresentation.ViewModel model =
                OperationsAuditPresentation.from(payload(response), OperationsTimeFormat::shortTime);
        showContent(model.stateLabel, OperationsAuditContent.create(activity, theme, model), false);
    }

    private void showContent(String state, View content, boolean reviewed) {
        layout.state.setText(state);
        layout.detailsCard.setVisibility(View.GONE);
        layout.actions.removeAllViews();
        if (reviewed) {
            addReview.run();
        }
        layout.actions.addView(content, new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT));
    }

    private static JSONObject payload(JSONObject response) {
        JSONObject data = response == null ? null : response.optJSONObject("data");
        return data == null ? response : data;
    }
}
