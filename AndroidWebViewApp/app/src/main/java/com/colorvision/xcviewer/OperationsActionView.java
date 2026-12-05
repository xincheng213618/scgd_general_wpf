package com.colorvision.xcviewer;

import android.app.Activity;
import android.view.View;
import android.widget.Button;
import android.widget.LinearLayout;
import android.widget.TextView;
import android.widget.Toast;

import com.google.android.material.appbar.MaterialToolbar;
import com.google.android.material.button.MaterialButton;
import com.google.android.material.progressindicator.LinearProgressIndicator;
import com.google.android.material.snackbar.Snackbar;

/** Renders action feedback in the shared operations page. */
final class OperationsActionView {
    private final Activity activity;
    private final MaterialToolbar title;
    private final TextView status;
    private final TextView details;
    private final LinearProgressIndicator progress;
    private final View snackbarHost;
    private final LinearLayout actions;

    OperationsActionView(Activity activity, MaterialToolbar title, TextView status,
            TextView details, LinearProgressIndicator progress, View snackbarHost, LinearLayout actions) {
        this.activity = activity;
        this.title = title;
        this.status = status;
        this.details = details;
        this.progress = progress;
        this.snackbarHost = snackbarHost;
        this.actions = actions;
    }

    boolean isClosing() {
        return activity.isFinishing() || activity.isDestroyed();
    }

    CharSequence showBusy(int statusResId) {
        return showBusy(activity.getText(statusResId));
    }

    CharSequence showBusy(CharSequence label) {
        CharSequence previous = status.getText();
        progress.setVisibility(View.VISIBLE);
        status.setText(label);
        return previous;
    }

    void restore(CharSequence previousStatus) {
        hideProgress();
        status.setText(previousStatus);
    }

    void toast(String message) {
        Toast.makeText(activity, message, Toast.LENGTH_LONG).show();
    }

    void feedback(String message, Runnable showJobs) {
        Snackbar feedback = Snackbar.make(snackbarHost, message, Snackbar.LENGTH_LONG);
        if (showJobs != null) {
            feedback.setAction("查看作业", view -> showJobs.run());
        }
        feedback.show();
    }

    void showRestartBusy() {
        showBusy(R.string.operations_restart_checking);
        title.setTitle(R.string.operations_restart_title);
        details.setText(R.string.operations_restart_disconnect_note);
    }

    void showRestartFailure(Exception failure, Runnable reconnect, Runnable jobs, Runnable selfCheck) {
        hideProgress();
        title.setTitle(R.string.operations_restart_failed_title);
        status.setText(OperationsErrorPresentation.readable(failure));
        details.setText(R.string.operations_restart_failed_details);
        actions.removeAllViews();
        addButton("重新连接运维通道", reconnect);
        addButton("查看作业时间线", jobs);
        addButton("运行连接自检", selfCheck);
    }

    void showDeploymentReceipt(String result) {
        status.setText("部署确认已记录");
        details.setText(result);
    }

    void showWindowResult(String result, String audit) {
        hideProgress();
        status.setText(result);
        details.setText(activity.getString(R.string.operations_window_action_audit_details, audit));
    }

    void showFlowCheck(boolean available) {
        hideProgress();
        status.setText(available ? "检测运行中 · 等待确认" : "当前没有可取消的主检测");
        details.setText(available
                ? R.string.operations_cancel_flow_toolbox_available_details
                : R.string.operations_cancel_flow_toolbox_unavailable_details);
    }

    void hideProgress() {
        progress.setVisibility(View.GONE);
    }

    private void addButton(String label, Runnable action) {
        Button button = new MaterialButton(activity);
        button.setText(label);
        button.setOnClickListener(view -> action.run());
        float density = activity.getResources().getDisplayMetrics().density;
        LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, Math.round(50 * density));
        params.setMargins(0, 0, 0, Math.round(10 * density));
        actions.addView(button, params);
    }
}
