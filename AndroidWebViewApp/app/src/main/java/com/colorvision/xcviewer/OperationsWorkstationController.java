package com.colorvision.xcviewer;

import android.os.Handler;
import android.os.Looper;

import org.json.JSONObject;

import java.util.concurrent.Executor;

/** Owns foreground window controls and cancellation of the current main inspection. */
final class OperationsWorkstationController {
    private final AppPreferences preferences;
    private final Executor worker;
    private final OperationsActionView view;
    private final OperationsLiveMonitorController monitor;
    private final Host host;
    private final Handler main = new Handler(Looper.getMainLooper());
    private WindowAttempt windowAttempt;
    private OperationsActionOrigin flowCheck;
    private CancelAttempt cancellation;
    private boolean closed;

    OperationsWorkstationController(AppPreferences preferences, Executor worker,
            OperationsActionView view, OperationsLiveMonitorController monitor, Host host) {
        this.preferences = preferences;
        this.worker = worker;
        this.view = view;
        this.monitor = monitor;
        this.host = host;
    }

    void showWindow() {
        runWindow(WindowAction.SHOW, host.origin());
    }

    void confirmMinimizeWindow() {
        OperationsActionOrigin origin = host.origin();
        host.confirm("最小化电脑主窗口",
                "该操作会立即最小化已连接电脑上的 ColorVision 主窗口，并写入运维审计。",
                "取消", "最小化", () -> runWindow(WindowAction.MINIMIZE, origin));
    }

    private void runWindow(WindowAction action, OperationsActionOrigin origin) {
        if (origin.relay || !beginOn(origin)) {
            return;
        }
        if (windowAttempt != null && hasCurrentPairing(windowAttempt.origin)) {
            view.feedback("电脑主窗口操作正在进行，请等待本次结果", null);
            return;
        }
        host.prepareWindowAction();
        WindowAttempt requested = new WindowAttempt(
                origin, view.showBusy("正在执行安全桌面操作…"));
        windowAttempt = requested;
        OperationsDirectJobProtocol.Target target = origin.directTarget(preferences);
        worker.execute(() -> {
            try {
                JSONObject data = target.post(action.path, new JSONObject()).optJSONObject("data");
                String audit = data == null ? action.success : data.optString("message", action.success);
                main.post(() -> finishWindow(requested, action, audit, null));
            } catch (Exception failure) {
                main.post(() -> finishWindow(requested, action, "", failure));
            }
        });
    }

    private void finishWindow(WindowAttempt requested, WindowAction action,
            String audit, Exception failure) {
        if (windowAttempt != requested) {
            return;
        }
        windowAttempt = null;
        if (!owns(requested.origin)) {
            return;
        }
        if (failure != null) {
            view.restore(requested.previousStatus);
            view.feedback("电脑主窗口操作未完成 · " + OperationsErrorPresentation.readable(failure), null);
            return;
        }
        switch (requested.origin.destination) {
            case OperationsDestinationState.TRIAGE:
                view.restore(requested.previousStatus);
                host.refreshProblems();
                view.feedback(action.success + " · 正在刷新问题状态", null);
                break;
            case OperationsDestinationState.TOOLS:
                host.showTools();
                view.feedback(action.success, null);
                break;
            default:
                view.showWindowResult(action.success, audit);
        }
    }

    void checkAndConfirmFlowCancellation() {
        OperationsActionOrigin origin = host.origin();
        if (origin.relay || isCancellingFlow()
                || (flowCheck != null && owns(flowCheck)) || !beginOn(origin)) {
            return;
        }
        flowCheck = origin;
        view.showBusy("正在核对当前检测状态…");
        OperationsDirectJobProtocol.Target target = origin.directTarget(preferences);
        worker.execute(() -> {
            try {
                JSONObject response = target.get("/ops/v1/flow/runtime");
                JSONObject data = response.optJSONObject("data");
                JSONObject flow = data == null ? response : data;
                boolean available = flow.optBoolean("available", false)
                        && flow.optBoolean("isActive", false)
                        && flow.optBoolean("cancelAvailable", false);
                main.post(() -> finishFlowCheck(origin, available, null));
            } catch (Exception failure) {
                main.post(() -> finishFlowCheck(origin, false, failure));
            }
        });
    }

    private void finishFlowCheck(OperationsActionOrigin origin, boolean available, Exception failure) {
        if (flowCheck != origin) {
            return;
        }
        flowCheck = null;
        if (!owns(origin)) {
            return;
        }
        if (failure != null) {
            host.showError(failure);
            return;
        }
        host.setDashboardCanCancel(available);
        view.showFlowCheck(available);
        confirmFlowCancellation(available);
    }

    void confirmFlowCancellation(boolean available) {
        if (!available) {
            view.toast("当前没有可取消的主检测");
            return;
        }
        OperationsActionOrigin origin = host.origin();
        if (isCancellingFlow() || !beginOn(origin)) {
            return;
        }
        host.confirm("取消当前检测？",
                origin.relay
                        ? "只会向已配对电脑当前主工作区正在执行的检测发送取消请求，不会选择、启动或修改其他流程，也不接受远程参数。请求由本机设备密钥签名，电脑核验后执行并返回签名收据。"
                        : "只会向当前主工作区正在执行的检测发送取消请求，不会选择、启动或修改其他流程，也不接受远程参数。确认后立即执行并记录审计。",
                "继续观察", "确认取消检测", () -> {
                    if (!owns(origin) || isCancellingFlow()) {
                        return;
                    }
                    if (origin.relay) {
                        host.submitRelayTask(OperationsRelayPolicy.CAPABILITY_CANCEL_FLOW);
                    } else {
                        submitFlowCancellation(origin);
                    }
                });
    }

    private void submitFlowCancellation(OperationsActionOrigin origin) {
        boolean fromMonitor = monitor.isVisible();
        CancelAttempt requested = new CancelAttempt(
                origin, fromMonitor, !fromMonitor && host.isShowingDashboardSummary(),
                monitor.beginCancellation());
        cancellation = requested;
        view.showBusy("正在提交并确认取消请求…");
        OperationsDirectJobProtocol.Target target = origin.directTarget(preferences);
        worker.execute(() -> {
            try {
                JSONObject job = OperationsDirectJobProtocol.createAndApprove(
                        target, "ops.flow.cancel", "已配对手机明确取消当前主检测",
                        new JSONObject(), "invalid_flow_cancel_job", "已配对手机明确确认取消当前主检测");
                boolean completed = "completed".equals(job.optString("status", ""));
                main.post(() -> finishCancellation(requested, completed, null));
            } catch (Exception failure) {
                main.post(() -> finishCancellation(requested, false, failure));
            }
        });
    }

    private void finishCancellation(CancelAttempt requested, boolean completed, Exception failure) {
        if (cancellation != requested) {
            return;
        }
        cancellation = null;
        if (!owns(requested.origin) || !monitor.finishCancellation(requested.monitorGeneration)) {
            return;
        }
        host.setDashboardCanCancel(false);
        if (failure != null) {
            host.showError(failure);
            if (requested.fromMonitor) {
                monitor.scheduleRefresh();
            }
            return;
        }
        view.hideProgress();
        view.toast(completed ? "已向当前检测发送取消请求" : "当前检测未取消，已保留审计结果");
        if (requested.fromMonitor) {
            monitor.refresh(true);
        } else if (requested.fromDashboard) {
            host.showOverview();
        } else {
            host.showTools();
        }
    }

    private boolean isCancellingFlow() {
        return cancellation != null && hasCurrentPairing(cancellation.origin);
    }

    void close() {
        closed = true;
        windowAttempt = null;
        flowCheck = null;
        cancellation = null;
    }

    private boolean beginOn(OperationsActionOrigin origin) {
        if (closed || view.isClosing()) {
            return false;
        }
        if (!hasCurrentPairing(origin)) {
            host.targetChanged();
            return false;
        }
        return owns(origin);
    }

    private boolean hasCurrentPairing(OperationsActionOrigin origin) {
        return !closed && !view.isClosing() && origin.isCurrentPairing(host.origin(), preferences);
    }

    private boolean owns(OperationsActionOrigin origin) {
        OperationsActionOrigin current = host.origin();
        return !closed && !view.isClosing() && origin.isCurrentPairing(current, preferences)
                && origin.isCurrentPage(current);
    }

    interface Host {
        OperationsActionOrigin origin();

        void confirm(String heading, String body, String cancel, String accept, Runnable confirmed);

        void targetChanged();

        void prepareWindowAction();

        boolean isShowingDashboardSummary();

        void setDashboardCanCancel(boolean available);

        void refreshProblems();

        void showTools();

        void showOverview();

        void showError(Exception failure);

        void submitRelayTask(String capabilityId);
    }

    private enum WindowAction {
        SHOW("/ops/v1/actions/window/show", "主窗口已显示"),
        MINIMIZE("/ops/v1/actions/window/minimize", "主窗口已最小化");

        final String path;
        final String success;

        WindowAction(String path, String success) {
            this.path = path;
            this.success = success;
        }
    }

    private static final class WindowAttempt {
        final OperationsActionOrigin origin;
        final CharSequence previousStatus;

        WindowAttempt(OperationsActionOrigin origin, CharSequence previousStatus) {
            this.origin = origin;
            this.previousStatus = previousStatus;
        }
    }

    private static final class CancelAttempt {
        final OperationsActionOrigin origin;
        final boolean fromMonitor;
        final boolean fromDashboard;
        final int monitorGeneration;

        CancelAttempt(OperationsActionOrigin origin, boolean fromMonitor, boolean fromDashboard,
                int monitorGeneration) {
            this.origin = origin;
            this.fromMonitor = fromMonitor;
            this.fromDashboard = fromDashboard;
            this.monitorGeneration = monitorGeneration;
        }
    }
}
