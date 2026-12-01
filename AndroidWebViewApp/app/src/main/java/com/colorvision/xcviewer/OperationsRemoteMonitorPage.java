package com.colorvision.xcviewer;

import android.view.View;
import android.widget.Toast;

import org.json.JSONObject;

final class OperationsRemoteMonitorPage {
    private final OperationsActivityLayout layout;
    private final OperationsDashboardUi ui;
    private final OperationsCapabilityDetailsView details;
    private final OperationsSignedMonitorReader reader;
    private final Host host;

    OperationsRemoteMonitorPage(OperationsActivityLayout layout, OperationsDashboardUi ui,
            OperationsCapabilityDetailsView details, OperationsSignedMonitorReader reader, Host host) {
        this.layout = layout;
        this.ui = ui;
        this.details = details;
        this.reader = reader;
        this.host = host;
    }

    void open(String section, JSONObject snapshot) {
        JSONObject monitor = OperationsRemoteMonitorPresentation.monitor(snapshot);
        if (monitor == null) {
            Toast.makeText(layout.actions.getContext(), "远程状态暂不可用，请刷新后重试", Toast.LENGTH_LONG).show();
            return;
        }
        render(section, monitor);
    }

    void leavePage() {
        reader.leavePage();
    }

    private void render(String section, JSONObject monitor) {
        host.enter();
        layout.progress.setVisibility(View.GONE);
        layout.title.setTitle(OperationsRemoteMonitorPresentation.title(section));
        if ("performance".equals(section)) {
            details.showPerformance(monitor.optJSONObject("performance"), true, null);
        } else {
            layout.state.setText("电脑签名远程状态");
            layout.details.setText(layout.actions.getContext().getString(
                    R.string.operations_remote_monitor_signed_summary,
                    OperationsRemoteMonitorPresentation.format(section, monitor)));
            ui.clear();
        }
        ui.addContent(ui.createDashboardActionRow(
                ui.dashboardButton("刷新远程状态", view -> refresh(section)),
                ui.dashboardButton(host.backLabel(), view -> host.back())));
        host.scheduleHeartbeat();
    }

    private void refresh(String section) {
        OperationsForegroundConnectionController.Binding binding = host.binding();
        if (binding == null) {
            return;
        }
        layout.progress.setVisibility(View.VISIBLE);
        layout.state.setText("正在读取电脑签名状态…");
        reader.read(binding, (snapshot, monitor, failure) -> {
            if (!host.owns(binding)) {
                return;
            }
            if (failure == null) {
                host.cacheSnapshot(snapshot);
                render(section, monitor);
            } else {
                host.showError(failure);
            }
        });
    }

    interface Host {
        void enter();
        OperationsForegroundConnectionController.Binding binding();
        boolean owns(OperationsForegroundConnectionController.Binding binding);
        void cacheSnapshot(JSONObject snapshot);
        void showError(Exception failure);
        void scheduleHeartbeat();
        String backLabel();
        void back();
    }
}
