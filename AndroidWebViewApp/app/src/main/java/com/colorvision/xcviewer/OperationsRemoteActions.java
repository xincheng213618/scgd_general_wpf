package com.colorvision.xcviewer;

import android.app.Activity;
import android.os.Build;
import android.os.SystemClock;
import android.widget.Toast;

import org.json.JSONObject;

import java.io.File;
import java.util.concurrent.ScheduledThreadPoolExecutor;

/** Coordinates relay confirmations, signed receipt screens, and verified evidence handoff. */
final class OperationsRemoteActions implements OperationsRemoteTaskController.Host {
    private final Activity activity;
    private final AppPreferences preferences;
    private final OperationsActivityLayout layout;
    private final OperationsDashboardUi dashboard;
    private final OperationsEvidenceStore evidenceStore;
    private final OperationsEvidenceView evidenceView;
    private final OperationsEvidenceActions evidenceActions;
    private final Navigation navigation;
    private final ScheduledThreadPoolExecutor worker = new ScheduledThreadPoolExecutor(3);
    private final OperationsRemoteTaskController tasks;
    private OperationsRemoteTaskView taskView;
    private OperationsRemoteTaskController.Page previewPage;

    OperationsRemoteActions(Activity activity, AppPreferences preferences, OperationsActivityLayout layout,
            OperationsDashboardUi dashboard, OperationsEvidenceStore evidenceStore,
            OperationsEvidenceView evidenceView, OperationsEvidenceActions evidenceActions,
            Navigation navigation) {
        this.activity = activity;
        this.preferences = preferences;
        this.layout = layout;
        this.dashboard = dashboard;
        this.evidenceStore = evidenceStore;
        this.evidenceView = evidenceView;
        this.evidenceActions = evidenceActions;
        this.navigation = navigation;
        worker.setRemoveOnCancelPolicy(true);
        tasks = new OperationsRemoteTaskController(preferences, worker,
                activity::runOnUiThread, SystemClock::elapsedRealtime, this);
    }

    boolean allows(String capabilityId) {
        OperationsForegroundConnectionController.Binding binding = navigation.origin().binding;
        return binding != null && allows(capabilityId, binding.hostId);
    }

    private boolean allows(String capabilityId, String hostId) {
        JSONObject verifiedSnapshot = OperationsRemoteMonitorPresentation.forHost(
                navigation.verifiedSnapshot(), hostId);
        return new OperationsRemoteCapabilityPolicy(verifiedSnapshot, System.currentTimeMillis())
                .allows(capabilityId, Build.VERSION.SDK_INT);
    }

    void readFailureEvidence() {
        if (!allows(OperationsRelayPolicy.CAPABILITY_READ_FAILURE_EVIDENCE)) {
            notify("电脑签名状态已过期或未声明该能力，请先刷新远程状态", Toast.LENGTH_LONG);
            return;
        }
        submit(OperationsRelayPolicy.CAPABILITY_READ_FAILURE_EVIDENCE, new JSONObject());
    }

    void confirmWindowSnapshot() {
        String capability = OperationsRelayPolicy.CAPABILITY_CAPTURE_WINDOW_SNAPSHOT;
        OperationsActionOrigin origin = navigation.origin();
        if (origin.binding == null || !allows(capability, origin.binding.hostId)) {
            String message = OperationsE2eIdentity.isSupported()
                    ? "电脑签名状态已过期或未声明端到端快照能力，请先刷新远程状态"
                    : "远程端到端快照需要 Android 12 或更高版本；现场局域网快照仍可使用";
            notify(message, Toast.LENGTH_LONG);
            return;
        }
        navigation.confirm("采集远程主窗口快照？",
                "只会捕获当前 ColorVision 主窗口的一张 JPEG，不会捕获整个桌面或连续录屏；画面可能包含当前可见的业务图像。\n\n确认后，电脑会为本次快照端到端加密。固定站点只能短时保存最多 5 分钟的密文，无法查看画面；手机校验电脑签名、密文完整性、加密标签、JPEG 格式与尺寸后才会在应用内预览。",
                "确认采集", () -> {
                    if (!origin.isCurrentPage(navigation.origin())) {
                        return;
                    }
                    if (!allows(capability, origin.binding.hostId)) {
                        notify("电脑签名状态已变化，请刷新远程状态后重试", Toast.LENGTH_LONG);
                        return;
                    }
                    submit(origin, capability, hostId -> OperationsRemoteWindowSnapshot.createRequestPayload(
                            new OperationsE2eIdentity(hostId).getPublicKeySpki()));
                });
    }

    void confirmMinimizeWindow() {
        confirmTask(OperationsRelayPolicy.CAPABILITY_MINIMIZE_WINDOW, "远程最小化电脑主窗口",
                "只会最小化已配对电脑上的 ColorVision 主窗口。请求由本机设备密钥签名，电脑核验后执行并返回签名收据。",
                "最小化");
    }

    void confirmDiagnostics() {
        confirmTask(OperationsRelayPolicy.CAPABILITY_REQUEST_DIAGNOSTICS, "申请远程诊断包",
                "提交后，现场人员需在电脑端确认，电脑才会生成脱敏诊断包。生成后可在同一局域网查看作业并下载。",
                "提交申请");
    }

    void confirmMessageRecovery() {
        confirmTask(OperationsRelayPolicy.CAPABILITY_RECOVER_MESSAGE_CHANNEL, "远程恢复电脑消息通道",
                "只会检查并恢复已配对电脑当前 ColorVision 的既有消息连接和订阅。不会修改地址、Topic、凭据或重启 Windows 服务；通道已健康时不会主动断开。",
                "确认恢复");
    }

    void confirmMqttRestart() {
        String capability = OperationsRelayPolicy.CAPABILITY_RESTART_MQTT;
        if (!allows(capability)) {
            notify("电脑签名状态尚未确认固定 MQTT 服务可安全重启", Toast.LENGTH_LONG);
            return;
        }
        confirmTask(capability, "远程重启 MQTT 服务？",
                "只会通过已配对电脑的 ColorVisionServiceHost 重启固定的本机 Mosquitto 服务。消息与检测设备通信会短暂中断并自动恢复；不会选择服务、地址、Topic、命令、路径或参数。",
                "确认重启");
    }

    private void confirmTask(String capability, String title, String body, String accept) {
        OperationsActionOrigin origin = navigation.origin();
        navigation.confirm(title, body, accept, () -> submit(origin, capability, hostId -> new JSONObject()));
    }

    void submit(String capabilityId, JSONObject payload) {
        submit(navigation.origin(), capabilityId, hostId -> payload);
    }

    private void submit(OperationsActionOrigin origin, String capabilityId,
            OperationsRemoteTaskController.Payload payload) {
        if (isClosing()) {
            return;
        }
        OperationsActionOrigin current = navigation.origin();
        if (!origin.isCurrentPage(current)) {
            return;
        }
        OperationsForegroundConnectionController.Binding binding = origin.binding;
        if (!origin.isCurrentPairing(current, preferences) || binding.relay == null) {
            navigation.targetChanged();
            return;
        }
        if (!allows(capabilityId, binding.hostId)) {
            notify("电脑签名能力或运行状态已变化，请刷新工具可用性", Toast.LENGTH_LONG);
            return;
        }
        if (!tasks.submit(newPage(binding, capabilityId), payload)) {
            notify("这台电脑有一项请求正在提交", Toast.LENGTH_SHORT);
        }
    }

    boolean hasRecentRequest() {
        return tasks.hasRecentRequest(preferences.getOperationsHostId());
    }

    void openRecentRequest() {
        String hostId = preferences.getOperationsHostId();
        if (tasks.reopenSubmission(hostId)) {
            return;
        }
        if (tasks.isSubmitting(hostId)) {
            notify("这台电脑的请求仍在提交，请稍后查看", Toast.LENGTH_SHORT);
            return;
        }
        OperationsProfileRegistry.RelayTask task = preferences.getOperationsRelayTask(hostId);
        String revision = preferences.getOperationsPairingRevision(hostId);
        if (task == null || revision == null) {
            notify("这台电脑还没有远程请求记录", Toast.LENGTH_SHORT);
            return;
        }
        OperationsForegroundConnectionController.Binding binding = navigation.origin().binding;
        if (binding == null || binding.relay == null || !binding.hostId.equals(hostId)
                || !binding.revision.equals(revision) || !preferences.isActiveOperationsPairing(hostId, revision)) {
            navigation.targetChanged();
            return;
        }
        tasks.openStoredRequest(newPage(binding, task.capabilityId), task);
    }

    private OperationsRemoteTaskController.Page newPage(
            OperationsForegroundConnectionController.Binding binding, String capability) {
        return new OperationsRemoteTaskController.Page(binding.hostId, binding.revision,
                preferences.getOrCreateDeviceId(), binding.relay, binding.direct, capability);
    }

    @Override
    public void openPage(OperationsRemoteTaskController.Page page, boolean recentlyOpened) {
        navigation.enterReceipt(recentlyOpened);
        taskView = OperationsRemoteTaskView.attach(layout, dashboard, recentlyOpened, page.isDiagnostic(),
                navigation.backLabel(), new OperationsRemoteTaskView.Actions() {
                    @Override
                    public void openSnapshot() {
                        OperationsRemoteActions.this.openSnapshot(page);
                    }

                    @Override
                    public void checkReceipt() {
                        tasks.readReceipt(page, false);
                    }

                    @Override
                    public void readLocalDiagnostic() {
                        tasks.readLocalDiagnostic(page);
                    }

                    @Override
                    public void downloadDiagnostic() {
                        tasks.confirmDiagnosticDownload(page);
                    }

                    @Override
                    public void back() {
                        navigation.back();
                    }
                });
    }

    @Override
    public void renderPage(OperationsRemoteTaskController.Page page) {
        if (taskView != null && taskView.render(page)) {
            navigation.clearFlowCancelAvailability();
        }
    }

    @Override
    public boolean isTargetCurrent(OperationsRemoteTaskController.Page page) {
        OperationsForegroundConnectionController.Binding binding = navigation.origin().binding;
        return !isClosing() && binding != null && page.client == binding.relay
                && page.directClient == binding.direct && page.pairingRevision.equals(binding.revision)
                && preferences.isActiveOperationsPairing(page.hostId, page.pairingRevision);
    }

    @Override
    public boolean isForeground() {
        return navigation.isForeground();
    }

    @Override
    public void reconcileTarget() {
        navigation.reconcileTarget();
    }

    @Override
    public void confirmDiagnosticDownload(Runnable action) {
        evidenceActions.confirmDiagnosticShare(action);
    }

    @Override
    public File readDiagnosticFile(OperationsApiClient client, String jobId) throws Exception {
        return evidenceStore.readDiagnostic(client, jobId);
    }

    @Override
    public void shareDiagnosticFile(File file) {
        evidenceView.shareDiagnostic(evidenceStore.diagnosticUri(file));
    }

    private void openSnapshot(OperationsRemoteTaskController.Page page) {
        OperationsRemoteWindowSnapshot.Receipt receipt = tasks.beginSnapshotDownload(page);
        if (receipt == null) {
            return;
        }
        String taskId = page.task.taskId;
        evidenceStore.clearRemoteSnapshots();
        worker.execute(() -> {
            try {
                OperationsEvidenceStore.Snapshot snapshot = evidenceStore.readRemoteSnapshot(page, receipt);
                activity.runOnUiThread(() -> showSnapshot(page, taskId, receipt, snapshot));
            } catch (Exception failure) {
                activity.runOnUiThread(() -> tasks.finishSnapshotDownload(page, failure));
            }
        });
    }

    private void showSnapshot(OperationsRemoteTaskController.Page page, String taskId,
            OperationsRemoteWindowSnapshot.Receipt receipt, OperationsEvidenceStore.Snapshot snapshot) {
        if (!tasks.isCurrent(page) || !isForeground()) {
            snapshot.discard();
            tasks.finishSnapshotDownload(page, null);
            return;
        }
        tasks.finishSnapshotDownload(page, null);
        detachTaskView();
        previewPage = page;
        evidenceView.showSnapshot(snapshot, true, null, navigation.backLabel(), navigation::back);
        acknowledgeSnapshot(page, taskId, receipt.sealedSha256, snapshot.bytes);
    }

    private void acknowledgeSnapshot(OperationsRemoteTaskController.Page page,
            String taskId, String sealedSha256, int sizeBytes) {
        worker.execute(() -> {
            boolean accepted;
            try {
                page.client.consumeWindowSnapshot(taskId, sealedSha256);
                accepted = true;
            } catch (Exception ignored) {
                accepted = false;
            }
            boolean confirmed = accepted;
            activity.runOnUiThread(() -> {
                if (previewPage == page && tasks.isCurrent(page)) {
                    evidenceView.showSnapshotReceipt(sizeBytes, true, confirmed);
                }
            });
        });
    }

    boolean hasChangedTarget() {
        return tasks.hasChangedTarget();
    }

    void onStart() {
        tasks.onStart();
    }

    void onResume() {
        tasks.onResume();
    }

    void onStop() {
        tasks.onStop();
    }

    void leave() {
        tasks.closePage();
        previewPage = null;
        detachTaskView();
    }

    void close() {
        leave();
        // A consented POST can still return a locator for its originating computer.
        worker.shutdown();
    }

    private void detachTaskView() {
        if (taskView != null) {
            taskView.detach();
            taskView = null;
        }
    }

    private boolean isClosing() {
        return activity.isFinishing() || activity.isDestroyed();
    }

    private void notify(String message, int duration) {
        Toast.makeText(activity, message, duration).show();
    }

    interface Navigation {
        OperationsActionOrigin origin();

        JSONObject verifiedSnapshot();

        boolean isForeground();

        void confirm(String heading, String body, String accept, Runnable confirmed);

        void enterReceipt(boolean recentlyOpened);

        String backLabel();

        void back();

        void clearFlowCancelAvailability();

        void targetChanged();

        void reconcileTarget();
    }
}
