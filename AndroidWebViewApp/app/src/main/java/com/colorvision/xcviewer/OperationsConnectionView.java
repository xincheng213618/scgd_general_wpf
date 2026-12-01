package com.colorvision.xcviewer;

import android.view.View;
import android.widget.Button;
import android.widget.TextView;

final class OperationsConnectionView {
    private final OperationsActivityLayout layout;
    private final OperationsDashboardUi ui;
    private final Routes routes;
    private boolean openingFromSettings;

    OperationsConnectionView(OperationsActivityLayout layout, OperationsDashboardUi ui, Routes routes) {
        this.layout = layout;
        this.ui = ui;
        this.routes = routes;
    }

    void showOpening(boolean fromSettings) {
        openingFromSettings = fromSettings;
        if (fromSettings) {
            layout.settingsProgress.setIndeterminate(true);
            layout.settingsProgress.setVisibility(View.VISIBLE);
            layout.title.setSubtitle("正在连接已配对电脑…");
        } else {
            layout.title.setTitle("正在连接");
            layout.details.setText("正在尝试首选通道。必要时会检查另一条安全通道。");
        }
    }

    void finishOpening() {
        if (openingFromSettings) {
            openingFromSettings = false;
            layout.settingsProgress.setVisibility(View.GONE);
            layout.title.setSubtitle(null);
        }
    }

    void showRecovery(Exception direct, Exception relay) {
        layout.progress.setVisibility(View.GONE);
        layout.title.setTitle("连接恢复");
        layout.state.setText(OperationsRecoveryOverview.waitingStatus());
        layout.details.setText(OperationsRecoveryOverview.failureSummary(
                OperationsErrorPresentation.readable(direct), OperationsErrorPresentation.readable(relay)));
        ui.clear();
        ui.addDashboardSection("恢复连接");
        ui.addDashboardWideAction(ui.dashboardPrimaryButton("立即重试", view -> routes.reconnect()));
        ui.addDashboardInfoCard(OperationsRecoveryOverview.automaticRetryNote());
        ui.addDashboardSection("需要排查");
        addRow(ui.dashboardButton("运行连接自检", view -> routes.selfCheck()),
                ui.dashboardButton("管理连接方式", view -> routes.connections()));
    }

    void check(OperationsForegroundConnectionController connection) {
        layout.progress.setVisibility(View.VISIBLE);
        layout.title.setTitle("连接自检");
        layout.state.setText("正在检查安全连接…");
        layout.details.setText(OperationsConnectionCheckPresentation.runningDescription());
        ui.clear();
        ui.addDashboardSection("检查说明");
        ui.addDashboardInfoCard("本次检查只读取连接状态，不会修改电脑、网络设置或配对资料。");
        connection.readSelfCheck(new OperationsForegroundConnectionController.PageListener<>() {
            @Override
            public void completed(OperationsProfileRegistry.Profile target, OperationsConnectionCheck.Result result) {
                showCheckResult(result, false);
            }

            @Override
            public void failed(Exception error) {
                showCheckResult(new OperationsConnectionCheck.Result(false, "无法启动连接自检",
                        "请稍后重试。若问题持续，请在连接方式中核对当前电脑的配对资料。",
                        "启动自检：" + OperationsErrorPresentation.readable(error)), false);
            }

            @Override
            public void pairingChanged() {
                routes.selfCheck();
            }
        });
    }

    private void showCheckResult(OperationsConnectionCheck.Result result, boolean expanded) {
        layout.progress.setVisibility(View.GONE);
        layout.title.setTitle("连接自检");
        layout.state.setText(OperationsConnectionCheckPresentation.status(result.success, result.heading));
        layout.details.setText(result.recommendation);
        ui.clear();
        ui.addDashboardSection("下一步");
        ui.addDashboardWideAction(ui.dashboardPrimaryButton(
                result.success ? "进入现场运维" : "再次运行连接自检",
                view -> {
                    if (result.success) {
                        routes.reconnect();
                    } else {
                        routes.selfCheck();
                    }
                }));
        addRow(ui.dashboardButton(result.success ? "再次运行连接自检" : "重新连接电脑",
                        view -> {
                            if (result.success) {
                                routes.selfCheck();
                            } else {
                                routes.reconnect();
                            }
                        }),
                ui.dashboardButton(routes.backLabel(), view -> routes.back()));
        ui.addDashboardSection("诊断详情");
        ui.addDashboardInfoCard(OperationsConnectionCheckPresentation.diagnosticSummary(result.completedCheckCount));
        ui.addDashboardWideAction(ui.dashboardButton(
                OperationsConnectionCheckPresentation.detailsAction(result.completedCheckCount, expanded),
                view -> showCheckResult(result, !expanded)));
        if (expanded) {
            TextView details = ui.addDashboardInfoCard(result.technicalDetails);
            details.setTextIsSelectable(true);
        }
    }

    private void addRow(Button left, Button right) {
        ui.addContent(ui.createDashboardActionRow(left, right));
    }

    interface Routes {
        void reconnect();
        void selfCheck();
        void connections();
        String backLabel();
        void back();
    }
}
