package com.colorvision.xcviewer;

import android.app.Activity;
import android.view.View;
import android.widget.Toast;

import java.util.List;

final class OperationsDirectJobsView implements OperationsDirectJobsController.Host {
    private final Activity activity;
    private final OperationsActivityLayout layout;
    private final OperationsLocalPageActions pageActions;
    private final OperationsEvidenceActions evidence;
    private final Visibility visibility;

    OperationsDirectJobsView(Activity activity, OperationsActivityLayout layout,
            OperationsLocalPageActions pageActions, OperationsEvidenceActions evidence, Visibility visibility) {
        this.activity = activity;
        this.layout = layout;
        this.pageActions = pageActions;
        this.evidence = evidence;
        this.visibility = visibility;
    }

    @Override
    public boolean isVisible() {
        return visibility.isVisible();
    }

    @Override
    public void showBusy() {
        showProgress();
        layout.state.setText("正在读取安全作业摘要…");
    }

    @Override
    public void showProgress() {
        layout.progress.setVisibility(View.VISIBLE);
    }

    @Override
    public void render(String status, String description, List<OperationsDirectJobsController.Action> choices) {
        layout.progress.setVisibility(View.GONE);
        layout.title.setTitle("作业与审批");
        layout.state.setText(status);
        layout.details.setText(description);
        layout.actions.removeAllViews();
        for (OperationsDirectJobsController.Action choice : choices) {
            layout.addStandaloneAction(choice.label, choice.invoke);
        }
        layout.addStandaloneAction(pageActions.backLabel(), pageActions::back);
    }

    @Override
    public void showError(Exception failure) {
        pageActions.showError(failure);
    }

    @Override
    public void feedback(String message) {
        Toast.makeText(activity, message, Toast.LENGTH_LONG).show();
    }

    @Override
    public void confirm(String heading, String body, String cancel, String positive, Runnable confirmed) {
        pageActions.confirm(heading, body, cancel, positive, confirmed);
    }

    @Override
    public void downloadDiagnostic(String jobId) {
        evidence.confirmDownloadDiagnostic(jobId);
    }

    @Override
    public void downloadSnapshot(String jobId) {
        evidence.confirmDownloadSnapshot(jobId);
    }

    interface Visibility {
        boolean isVisible();
    }
}
