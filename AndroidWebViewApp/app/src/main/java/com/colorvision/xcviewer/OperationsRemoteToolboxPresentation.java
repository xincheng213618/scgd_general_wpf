package com.colorvision.xcviewer;

import org.json.JSONObject;

import java.util.ArrayList;
import java.util.Collections;
import java.util.List;

final class OperationsRemoteToolboxPresentation {
    static final String ACTION_RECENT_REMOTE_TASK = "toolbox.remote.task.recent";

    private OperationsRemoteToolboxPresentation() {
    }

    static ViewModel from(
            JSONObject response,
            boolean hasRecentRemoteTask,
            int androidSdk,
            long nowMilliseconds) {
        OperationsRemoteCapabilityPolicy capabilities = new OperationsRemoteCapabilityPolicy(response, nowMilliseconds);
        boolean hostFresh = capabilities.fresh;
        boolean canShowWindow = capabilities.allows(OperationsRelayPolicy.CAPABILITY_SHOW_WINDOW, androidSdk);
        boolean canMinimizeWindow = capabilities.allows(OperationsRelayPolicy.CAPABILITY_MINIMIZE_WINDOW, androidSdk);
        boolean canCancelFlow = capabilities.allows(OperationsRelayPolicy.CAPABILITY_CANCEL_FLOW, androidSdk);
        boolean canRecoverMessage = capabilities.allows(OperationsRelayPolicy.CAPABILITY_RECOVER_MESSAGE_CHANNEL, androidSdk);
        boolean canRestartMqtt = capabilities.allows(OperationsRelayPolicy.CAPABILITY_RESTART_MQTT, androidSdk);
        boolean canRestartApplication = capabilities.allows(OperationsRelayPolicy.CAPABILITY_RESTART_APPLICATION, androidSdk);
        boolean canRequestDiagnostics = capabilities.allows(OperationsRelayPolicy.CAPABILITY_REQUEST_DIAGNOSTICS, androidSdk);
        boolean canReadFailures = capabilities.allows(OperationsRelayPolicy.CAPABILITY_READ_FAILURE_EVIDENCE, androidSdk);
        boolean canCaptureSnapshot = capabilities.allows(OperationsRelayPolicy.CAPABILITY_CAPTURE_WINDOW_SNAPSHOT, androidSdk);

        List<OperationsToolboxPresentation.Section> sections = new ArrayList<>();
        sections.add(section("窗口与检测",
                action(
                        OperationsToolboxPresentation.ACTION_SHOW_WINDOW,
                        "显示主窗口",
                        canShowWindow
                                ? "显示或还原当前电脑的 ColorVision 主窗口"
                                : "等待电脑最新签名状态与窗口控制能力",
                        canShowWindow),
                action(
                        OperationsToolboxPresentation.ACTION_MINIMIZE_WINDOW,
                        "最小化主窗口",
                        canMinimizeWindow
                                ? "最小化当前电脑的 ColorVision 主窗口 · 执行前确认"
                                : "等待电脑最新签名状态与窗口控制能力",
                        canMinimizeWindow),
                action(
                        OperationsToolboxPresentation.ACTION_CANCEL_FLOW,
                        "取消当前检测",
                        canCancelFlow
                                ? "电脑确认主检测正在运行且允许取消 · 执行前确认"
                                : "需要最新状态确认主检测正在运行且允许取消",
                        canCancelFlow)));
        sections.add(section("恢复",
                action(
                        OperationsToolboxPresentation.ACTION_RECOVER_MESSAGE,
                        "恢复消息通道",
                        canRecoverMessage
                                ? "按电脑现有配置恢复连接与订阅 · 执行前确认"
                                : "等待电脑最新签名状态与消息恢复能力",
                        canRecoverMessage),
                action(
                        OperationsToolboxPresentation.ACTION_RESTART_MQTT,
                        "重启 MQTT",
                        canRestartMqtt
                                ? "电脑确认检测空闲且固定服务可维护 · 执行前确认"
                                : "需要检测空闲、服务可维护与电脑最新签名状态",
                        canRestartMqtt),
                action(
                        OperationsToolboxPresentation.ACTION_RESTART_APPLICATION,
                        "重启 ColorVision",
                        canRestartApplication
                                ? "电脑确认主检测空闲 · 执行前确认"
                                : "需要电脑最新状态确认主检测空闲",
                        canRestartApplication)));
        sections.add(section("诊断与取证",
                action(
                        OperationsToolboxPresentation.ACTION_CREATE_DIAGNOSTIC,
                        hostFresh ? "请求远程诊断" : "排队请求诊断",
                        canRequestDiagnostics
                                ? hostFresh
                                        ? "提交只读诊断请求并核验电脑签名结果"
                                        : "电脑上线后处理；固定中继最多等待 15 分钟"
                                : "电脑尚未发布只读诊断能力",
                        canRequestDiagnostics),
                action(
                        OperationsToolboxPresentation.ACTION_FAILURES,
                        "崩溃与卡死线索",
                        canReadFailures
                                ? "读取七天内固定类别的电脑签名聚合线索"
                                : "等待电脑最新签名状态与只读线索能力",
                        canReadFailures),
                action(
                        OperationsToolboxPresentation.ACTION_CREATE_SNAPSHOT,
                        "主窗口快照",
                        snapshotSummary(canCaptureSnapshot, androidSdk),
                        canCaptureSnapshot)));
        sections.add(section("记录",
                action(
                        ACTION_RECENT_REMOTE_TASK,
                        "最近远程请求",
                        hasRecentRemoteTask
                                ? "核验最近一次请求的电脑签名状态与收据"
                                : "本机还没有可核验的远程请求",
                        hasRecentRemoteTask),
                action(
                        OperationsToolboxPresentation.ACTION_TIMELINE,
                        "运维时间线",
                        "查看本机保存的连接与后台守护状态变化",
                        true)));

        List<OperationsToolboxPresentation.Section> immutableSections =
                Collections.unmodifiableList(sections);
        OperationsToolboxPresentation.ViewModel toolbox =
                new OperationsToolboxPresentation.ViewModel(
                        immutableSections,
                        OperationsToolboxPresentation.enabledQuickActions(
                                immutableSections,
                                OperationsToolboxPresentation.ACTION_FAILURES,
                                ACTION_RECENT_REMOTE_TASK,
                                OperationsToolboxPresentation.ACTION_TIMELINE));
        String compactStateLabel = toolbox.enabledActionCount()
                + " / " + toolbox.actionCount() + " 项可用 · "
                + (hostFresh ? "电脑签名状态已核验" : "仅显示安全可用项");
        String summary = hostFresh
                ? "能力来自当前电脑刚刚签名的状态；改变运行状态的操作仍会再次确认。"
                : "电脑尚未提供新鲜签名状态；窗口、恢复与取证操作已暂停，"
                        + "只保留本机记录和电脑已发布的可排队诊断。";
        return new ViewModel(hostFresh, compactStateLabel, summary, toolbox);
    }

    static boolean isSupportedAction(String actionId) {
        switch (actionId) {
            case OperationsToolboxPresentation.ACTION_SHOW_WINDOW:
            case OperationsToolboxPresentation.ACTION_MINIMIZE_WINDOW:
            case OperationsToolboxPresentation.ACTION_CANCEL_FLOW:
            case OperationsToolboxPresentation.ACTION_RECOVER_MESSAGE:
            case OperationsToolboxPresentation.ACTION_RESTART_MQTT:
            case OperationsToolboxPresentation.ACTION_RESTART_APPLICATION:
            case OperationsToolboxPresentation.ACTION_CREATE_DIAGNOSTIC:
            case OperationsToolboxPresentation.ACTION_FAILURES:
            case OperationsToolboxPresentation.ACTION_CREATE_SNAPSHOT:
            case ACTION_RECENT_REMOTE_TASK:
            case OperationsToolboxPresentation.ACTION_TIMELINE:
                return true;
            default:
                return false;
        }
    }

    private static String snapshotSummary(boolean enabled, int androidSdk) {
        if (enabled) {
            return "端到端加密采集当前 ColorVision 主窗口 · 执行前确认";
        }
        if (androidSdk < OperationsRemoteWindowSnapshot.MINIMUM_ANDROID_SDK) {
            return "需要 Android 12 或更高版本；现场局域网快照不受影响";
        }
        return "等待电脑最新签名状态与端到端快照能力";
    }

    private static OperationsToolboxPresentation.Section section(
            String title, OperationsToolboxPresentation.Action... actions) {
        List<OperationsToolboxPresentation.Action> values = new ArrayList<>();
        Collections.addAll(values, actions);
        return new OperationsToolboxPresentation.Section(
                title, Collections.unmodifiableList(values));
    }

    private static OperationsToolboxPresentation.Action action(
            String actionId, String title, String summary, boolean enabled) {
        return new OperationsToolboxPresentation.Action(
                actionId, title, summary, enabled);
    }

    static final class ViewModel {
        final boolean hostFresh;
        final String compactStateLabel;
        final String summary;
        final OperationsToolboxPresentation.ViewModel toolbox;

        ViewModel(
                boolean hostFresh,
                String compactStateLabel,
                String summary,
                OperationsToolboxPresentation.ViewModel toolbox) {
            this.hostFresh = hostFresh;
            this.compactStateLabel = compactStateLabel;
            this.summary = summary;
            this.toolbox = toolbox;
        }
    }
}
