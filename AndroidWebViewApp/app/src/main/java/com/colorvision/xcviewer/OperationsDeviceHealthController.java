package com.colorvision.xcviewer;

import android.app.Activity;
import android.view.View;

import org.json.JSONObject;

import java.util.concurrent.ExecutorService;
import java.util.concurrent.Future;

/** Owns the direct read and matching device health sheet for one page visit. */
final class OperationsDeviceHealthController {
    private final Activity activity;
    private final AppPreferences preferences;
    private final ThemeManager theme;
    private final OperationsActivityLayout layout;
    private final ExecutorService worker;
    private final OperationsTriageDetailReviewController review;
    private final Host host;
    private Visit current;

    OperationsDeviceHealthController(Activity activity, AppPreferences preferences, ThemeManager theme,
            OperationsActivityLayout layout, ExecutorService worker, OperationsTriageDetailReviewController review,
            Host host) {
        this.activity = activity;
        this.preferences = preferences;
        this.theme = theme;
        this.layout = layout;
        this.worker = worker;
        this.review = review;
        this.host = host;
    }

    void open(boolean offerProblemCenter) {
        OperationsForegroundConnectionController.Binding binding = host.binding();
        if (binding == null || !isActive(binding)) {
            return;
        }
        leavePage();
        host.preparePage();
        Visit visit = new Visit(binding, offerProblemCenter);
        current = visit;
        layout.progress.setVisibility(View.VISIBLE);
        visit.work = worker.submit(() -> {
            try {
                JSONObject response = binding.direct.get("/ops/v1/devices/health");
                JSONObject data = response.optJSONObject("data");
                DeviceHealthPresentation.ViewModel model = DeviceHealthPresentation.from(data == null ? response : data);
                activity.runOnUiThread(() -> showSheet(visit, model));
            } catch (Exception failure) {
                activity.runOnUiThread(() -> {
                    if (isCurrent(visit)) {
                        visit.work = null;
                        host.showFailure(failure);
                    }
                });
            }
        });
    }

    private void showSheet(Visit visit, DeviceHealthPresentation.ViewModel model) {
        if (!isCurrent(visit)) {
            return;
        }
        visit.work = null;
        layout.progress.setVisibility(View.GONE);
        OperationsTriageDetailReviewController.DeviceReview deviceReview = review.deviceReviewFor(visit.binding);
        visit.sheet = DeviceHealthBottomSheet.show(activity, theme, model, OperationsTimeFormat.shortTime(model.observedAt),
                visit.offerProblemCenter, () -> {
                    if (isCurrent(visit)) {
                        open(visit.offerProblemCenter);
                    }
                }, () -> {
                    if (isCurrent(visit)) {
                        host.openProblems();
                    }
                }, () -> {
                    if (isCurrent(visit)) {
                        host.openRecoveryMonitor(model.attentionCount);
                    }
                }, deviceReview == null ? null : deviceReview.presentation,
                deviceReview == null ? null : deviceReview::setAcknowledged);
        review.attachDeviceReview(deviceReview, visit.sheet);
    }

    boolean hasChangedTarget() {
        return current != null && (current.work != null || current.sheet != null && current.sheet.isShowing())
                && !isActive(current.binding);
    }

    void leavePage() {
        Visit previous = current;
        current = null;
        if (previous == null) {
            return;
        }
        if (previous.work != null) {
            previous.work.cancel(true);
        }
        if (previous.sheet != null && previous.sheet.isShowing()) {
            previous.sheet.dismiss();
        }
    }

    private boolean isCurrent(Visit visit) {
        return current == visit && host.isPageVisible() && host.binding() == visit.binding
                && isActive(visit.binding) && !activity.isFinishing() && !activity.isDestroyed();
    }

    private boolean isActive(OperationsForegroundConnectionController.Binding binding) {
        return preferences.isActiveOperationsPairing(binding.hostId, binding.revision);
    }

    interface Host {
        OperationsForegroundConnectionController.Binding binding();
        boolean isPageVisible();
        void preparePage();
        void showFailure(Exception failure);
        void openProblems();
        void openRecoveryMonitor(int attentionCount);
    }

    private static final class Visit {
        final OperationsForegroundConnectionController.Binding binding;
        final boolean offerProblemCenter;
        Future<?> work;
        DeviceHealthBottomSheet.ReviewHandle sheet;

        Visit(OperationsForegroundConnectionController.Binding binding, boolean offerProblemCenter) {
            this.binding = binding;
            this.offerProblemCenter = offerProblemCenter;
        }
    }
}
