package com.colorvision.xcviewer;

import static com.colorvision.xcviewer.OperationsCapabilitySummary.PATH_MESSAGE_CHANNEL;
import static com.colorvision.xcviewer.OperationsCapabilitySummary.PATH_SERVICE_HEALTH;

import android.content.Context;
import android.os.Handler;
import android.os.Looper;

import org.json.JSONObject;

import java.util.EnumMap;
import java.util.Map;
import java.util.concurrent.Executor;

/** Owns local maintenance attempts and their replies for the confirmed pairing and page. */
final class OperationsMaintenanceController {
    private final Context context;
    private final AppPreferences preferences;
    private final Executor worker;
    private final OperationsApplicationRestartController applicationRestart;
    private final OperationsActionView view;
    private final Host host;
    private final Handler main = new Handler(Looper.getMainLooper());
    private final Map<Recovery, Attempt> recoveries = new EnumMap<>(Recovery.class);
    private OperationsActionOrigin deployment;
    private boolean closed;

    OperationsMaintenanceController(Context context, AppPreferences preferences, Executor worker,
            OperationsApplicationRestartController applicationRestart,
            OperationsActionView view, Host host) {
        this.context = context.getApplicationContext();
        this.preferences = preferences;
        this.worker = worker;
        this.applicationRestart = applicationRestart;
        this.view = view;
        this.host = host;
    }

    boolean isRestartingMqtt() {
        return isRunning(Recovery.MQTT);
    }

    boolean isRecoveringMessages() {
        return isRunning(Recovery.MESSAGE);
    }

    void confirmMqttRestart() {
        confirmRecovery(Recovery.MQTT,
                "确认重启 MQTT 服务",
                "确认后将立即通过 ColorVisionServiceHost 重启固定白名单中的 Mosquitto 服务，消息与设备通信可能短暂中断后自动恢复。手机不能选择其他服务、命令、路径或参数。",
                "确认重启");
    }

    void confirmMessageRecovery() {
        confirmRecovery(Recovery.MESSAGE,
                "确认恢复消息通道",
                "只在 ColorVision 消息客户端断开或订阅未就绪时，使用电脑当前已有配置重建连接并恢复已登记订阅。健康通道不会断开；手机不能填写地址、端口、Topic、凭据或其他参数。",
                "确认恢复");
    }

    private void confirmRecovery(Recovery recovery, String heading, String body, String accept) {
        if (isRunning(recovery)) {
            view.feedback(recovery.name + "正在进行，请等待本次结果", null);
            return;
        }
        OperationsActionOrigin origin = host.origin();
        host.confirm(heading, body, "取消", accept, () -> startRecovery(recovery, origin));
    }

    private boolean isRunning(Recovery recovery) {
        Attempt attempt = recoveries.get(recovery);
        return attempt != null && isCurrentTarget(attempt.origin);
    }

    private void startRecovery(Recovery recovery, OperationsActionOrigin origin) {
        if (origin.relay || !owns(origin) || isRunning(recovery)) {
            return;
        }
        Attempt attempt = new Attempt(origin, view.showBusy(recovery.busyLabel));
        recoveries.put(recovery, attempt);
        host.availabilityChanged(recovery == Recovery.MESSAGE);
        OperationsDirectJobProtocol.Target target = origin.directTarget(preferences);
        worker.execute(() -> {
            try {
                JSONObject job = runRecovery(recovery, target);
                boolean completed = "completed".equals(job.optString("status", ""));
                if (!completed && recovery == Recovery.MESSAGE) {
                    throw new IllegalStateException("message_channel_recovery_failed");
                }
                main.post(() -> finishRecovery(recovery, attempt, completed, null));
            } catch (Exception failure) {
                main.post(() -> finishRecovery(recovery, attempt, false, failure));
            }
        });
    }

    private static JSONObject runRecovery(Recovery recovery, OperationsDirectJobProtocol.Target target)
            throws Exception {
        JSONObject input = new JSONObject();
        if (recovery == Recovery.MQTT) {
            input.put("serviceId", "mosquitto");
            return OperationsDirectJobProtocol.createAndApprove(
                    target, "ops.service.restart", "现场 MQTT 通信恢复", input,
                    "mqtt_restart_job_missing", "已配对手机明确确认固定 MQTT 恢复");
        }
        return OperationsDirectJobProtocol.createAndApprove(
                target, "ops.messaging.reconnect", "现场消息通道恢复", input,
                "message_channel_recovery_job_missing", "已配对手机明确确认恢复当前消息通道");
    }

    private void finishRecovery(Recovery recovery, Attempt attempt, boolean completed, Exception failure) {
        if (recoveries.get(recovery) != attempt) {
            return;
        }
        recoveries.remove(recovery);
        if (!isCurrentTarget(attempt.origin)) {
            return;
        }
        host.availabilityChanged(recovery == Recovery.MESSAGE);
        OperationsActionOrigin origin = attempt.origin;
        OperationsActionOrigin visible = host.origin();
        if (!owns(origin) || !OperationsActionOriginPolicy.isVisible(
                origin.destination, origin.detailPath, visible.destination, visible.detailPath,
                recovery.detailPath)) {
            return;
        }
        if (failure != null) {
            view.restore(attempt.previousStatus);
            view.feedback(recovery.failureLabel + " · " + OperationsErrorPresentation.readable(failure), null);
        } else if (completed) {
            view.toast(recovery.successLabel);
            refreshOrigin(recovery, attempt);
        } else {
            view.toast("MQTT 重启未完成，请查看作业结果");
            view.restore(attempt.previousStatus);
            view.feedback("MQTT 重启未完成 · 当前页面保持不变", () -> {
                if (owns(origin)) {
                    host.showJobs();
                }
            });
        }
    }

    private void refreshOrigin(Recovery recovery, Attempt attempt) {
        switch (attempt.origin.destination) {
            case OperationsDestinationState.CAPABILITY_DETAIL:
                host.refreshDetail(recovery.detailPath);
                return;
            case OperationsDestinationState.TRIAGE:
                view.restore(attempt.previousStatus);
                host.refreshProblems();
                return;
            case OperationsDestinationState.TOOLS:
                host.showTools();
                return;
            default:
                if (recovery == Recovery.MQTT) {
                    host.showJobs();
                } else {
                    view.restore(attempt.previousStatus);
                }
        }
    }

    void confirmApplicationRestart() {
        OperationsActionOrigin origin = host.origin();
        host.confirm("确认重启 ColorVision",
                origin.relay
                        ? "确认后会通过设备签名中继重启当前 ColorVision。电脑先复核检测为空闲并返回已受理回执，新进程重新上线后再返回最终回执；不会选择程序、路径、命令或启动参数。"
                        : "确认后只会干净重启当前 ColorVision 应用，不会选择程序、路径、命令或启动参数。正在执行检测时电脑端会拒绝；重启期间会短暂断线，应用将保留配对资料并自动等待恢复。",
                "取消", "确认重启", () -> {
                    if (!owns(origin)) {
                        return;
                    }
                    if (origin.relay) {
                        host.submitRelayTask(OperationsRelayPolicy.CAPABILITY_RESTART_APPLICATION);
                    } else if (applicationRestart.start(origin.directTarget(preferences),
                            failure -> finishApplicationRestart(origin, failure))) {
                        view.showRestartBusy();
                    }
                });
    }

    private void finishApplicationRestart(OperationsActionOrigin origin, Exception failure) {
        if (!owns(origin)) {
            return;
        }
        if (failure == null) {
            view.hideProgress();
            view.toast("ColorVision 已完成重启并自动重连");
            host.showOverview();
        } else {
            host.showRestartFailure();
            view.showRestartFailure(failure, host::reconnect, host::showJobs, host::runConnectionCheck);
        }
    }

    void confirmDeploymentReceipt() {
        OperationsActionOrigin origin = host.origin();
        host.confirm("提交部署确认",
                "仅提交本移动伴侣当前版本的验证收据，不会触发远程部署。",
                "取消", "确认", () -> submitDeploymentReceipt(origin));
    }

    private void submitDeploymentReceipt(OperationsActionOrigin origin) {
        if (origin.relay || !owns(origin) || (deployment != null && isCurrentTarget(deployment))) {
            return;
        }
        deployment = origin;
        OperationsDirectJobProtocol.Target target = origin.directTarget(preferences);
        worker.execute(() -> {
            try {
                String version = context.getPackageManager().getPackageInfo(context.getPackageName(), 0).versionName;
                JSONObject body = new JSONObject();
                body.put("releaseId", "android-companion-" + version);
                body.put("version", version);
                body.put("status", "verified");
                body.put("evidenceSha256", "");
                JSONObject response = target.post("/ops/v1/deployment-receipts", body);
                String receipt = OperationsCapabilitySummary.pretty(response);
                main.post(() -> finishDeploymentReceipt(origin, receipt, null));
            } catch (Exception failure) {
                main.post(() -> finishDeploymentReceipt(origin, "", failure));
            }
        });
    }

    private void finishDeploymentReceipt(OperationsActionOrigin origin, String receipt, Exception failure) {
        if (deployment != origin) {
            return;
        }
        deployment = null;
        if (owns(origin)) {
            if (failure == null) {
                view.showDeploymentReceipt(receipt);
            } else {
                host.showError(failure);
            }
        }
    }

    void close() {
        closed = true;
        recoveries.clear();
        deployment = null;
    }

    private boolean owns(OperationsActionOrigin requested) {
        OperationsActionOrigin current = host.origin();
        return !closed && !view.isClosing() && requested.isCurrentPairing(current, preferences)
                && requested.isCurrentPage(current);
    }

    private boolean isCurrentTarget(OperationsActionOrigin requested) {
        return !closed && !view.isClosing() && requested.isCurrentPairing(host.origin(), preferences);
    }

    interface Host {
        OperationsActionOrigin origin();

        void confirm(String heading, String body, String cancel, String accept, Runnable confirmed);

        void availabilityChanged(boolean messages);

        void refreshDetail(String path);

        void refreshProblems();

        void showTools();

        void showJobs();

        void showOverview();

        void showRestartFailure();

        void reconnect();

        void runConnectionCheck();

        void showError(Exception failure);

        void submitRelayTask(String capabilityId);
    }

    private static final class Attempt {
        final OperationsActionOrigin origin;
        final CharSequence previousStatus;

        Attempt(OperationsActionOrigin origin, CharSequence previousStatus) {
            this.origin = origin;
            this.previousStatus = previousStatus;
        }
    }

    private enum Recovery {
        MQTT("MQTT 服务重启", PATH_SERVICE_HEALTH, R.string.operations_mqtt_restarting,
                "MQTT 消息服务已重启", "MQTT 重启未完成"),
        MESSAGE("消息通道恢复", PATH_MESSAGE_CHANNEL, R.string.operations_message_channel_recovering,
                "消息通道已就绪", "消息通道恢复未完成");

        final String name;
        final String detailPath;
        final int busyLabel;
        final String successLabel;
        final String failureLabel;

        Recovery(String name, String detailPath, int busyLabel, String successLabel, String failureLabel) {
            this.name = name;
            this.detailPath = detailPath;
            this.busyLabel = busyLabel;
            this.successLabel = successLabel;
            this.failureLabel = failureLabel;
        }
    }
}
