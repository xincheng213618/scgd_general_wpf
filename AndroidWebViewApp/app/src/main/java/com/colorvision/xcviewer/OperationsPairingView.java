package com.colorvision.xcviewer;

import android.content.Context;
import android.view.View;

import com.google.android.material.dialog.MaterialAlertDialogBuilder;

import java.util.List;

final class OperationsPairingView {
    private final Context context;
    private final OperationsActivityLayout layout;
    private final OperationsDashboardUi ui;

    OperationsPairingView(Context context, OperationsActivityLayout layout, OperationsDashboardUi ui) {
        this.context = context;
        this.layout = layout;
        this.ui = ui;
    }

    void showPage(String heading, String status, String description,
            OperationsPairingController.Progress indicator, List<OperationsPairingController.Action> choices) {
        layout.title.setTitle(heading);
        layout.state.setText(status);
        layout.details.setText(description);
        layout.progress.setVisibility(View.GONE);
        layout.progress.setIndeterminate(indicator != OperationsPairingController.Progress.WAITING);
        if (indicator == OperationsPairingController.Progress.WAITING) {
            layout.progress.setMax(PairingApprovalWaitPolicy.PROGRESS_MAXIMUM);
        }
        layout.progress.setProgress(0);
        layout.progress.setVisibility(indicator == OperationsPairingController.Progress.HIDDEN
                ? View.GONE : View.VISIBLE);
        layout.actions.removeAllViews();
        for (OperationsPairingController.Action choice : choices) {
            View.OnClickListener readChoice = view -> choice.invoke.run();
            switch (choice.style) {
                case PRIMARY:
                    ui.addDashboardWideAction(ui.dashboardPrimaryButton(choice.label, readChoice));
                    break;
                case STANDALONE:
                    layout.addStandaloneAction(choice.label, choice.invoke);
                    break;
                default:
                    ui.addDashboardWideAction(ui.dashboardButton(choice.label, readChoice));
                    break;
            }
        }
    }

    void updateCountdown(String status, int amount) {
        layout.state.setText(status);
        layout.progress.setProgress(amount);
    }

    void confirm(String heading, String message, String negativeLabel, Runnable negative,
            String positiveLabel, Runnable positive) {
        new MaterialAlertDialogBuilder(context)
                .setTitle(heading)
                .setMessage(message)
                .setNegativeButton(negativeLabel, negative == null ? null : (dialog, which) -> negative.run())
                .setPositiveButton(positiveLabel, (dialog, which) -> positive.run())
                .show();
    }
}
