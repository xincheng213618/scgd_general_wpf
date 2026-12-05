package com.colorvision.xcviewer;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

import org.junit.Test;

public class OperationsRemoteTaskPresentationTest {
    @Test
    public void requestLabelsUseOperatorLanguageAndHideUnknownCapabilityIds() {
        assertEquals("显示主窗口", OperationsRemoteTaskPresentation.operationLabel(
                OperationsRelayPolicy.CAPABILITY_SHOW_WINDOW));
        assertEquals("重启 MQTT", OperationsRemoteTaskPresentation.operationLabel(
                OperationsRelayPolicy.CAPABILITY_RESTART_MQTT));
        assertEquals("运维请求", OperationsRemoteTaskPresentation.operationLabel("ops.unknown"));
    }

    @Test
    public void completedCapabilitiesUseSpecificOutcomeText() {
        assertCompletedState(OperationsRelayPolicy.CAPABILITY_SHOW_WINDOW, "电脑主窗口已显示");
        assertCompletedState(OperationsRelayPolicy.CAPABILITY_MINIMIZE_WINDOW, "电脑主窗口已最小化");
        assertCompletedState(OperationsRelayPolicy.CAPABILITY_RECOVER_MESSAGE_CHANNEL, "电脑消息通道已就绪");
        assertCompletedState(OperationsRelayPolicy.CAPABILITY_RESTART_MQTT, "MQTT 消息服务已远程重启");
        assertCompletedState(OperationsRelayPolicy.CAPABILITY_RESTART_APPLICATION, "ColorVision 已远程重启并重新上线");
    }

    @Test
    public void evidenceCompletionPreservesValidatedFormattedResult() {
        OperationsRemoteTaskPresentation.Presentation result =
                OperationsRemoteTaskPresentation.create(
                        OperationsRelayPolicy.CAPABILITY_READ_FAILURE_EVIDENCE,
                        "completed",
                        "近七天：崩溃 0 · 卡死 1");

        assertEquals("崩溃与卡死线索已刷新", result.state);
        assertEquals("近七天：崩溃 0 · 卡死 1", result.details);
        assertFalse(result.clearFlowCancelAvailability);
    }

    @Test
    public void rejectedActionsExplainTheExactOperationThatDidNotRun() {
        assertFailedState(OperationsRelayPolicy.CAPABILITY_SHOW_WINDOW, "电脑主窗口未显示");
        assertFailedState(OperationsRelayPolicy.CAPABILITY_MINIMIZE_WINDOW, "电脑主窗口未最小化");
        assertFailedState(OperationsRelayPolicy.CAPABILITY_RECOVER_MESSAGE_CHANNEL, "电脑消息通道未恢复");
        assertFailedState(OperationsRelayPolicy.CAPABILITY_RESTART_MQTT, "MQTT 重启未确认成功");
        assertFailedState(OperationsRelayPolicy.CAPABILITY_RESTART_APPLICATION, "ColorVision 重启未确认成功");
    }

    @Test
    public void cancelAvailabilityClearsOnlyAfterTerminalCancelReceipt() {
        OperationsRemoteTaskPresentation.Presentation completed =
                OperationsRemoteTaskPresentation.create(
                        OperationsRelayPolicy.CAPABILITY_CANCEL_FLOW, "completed", "");
        OperationsRemoteTaskPresentation.Presentation rejected =
                OperationsRemoteTaskPresentation.create(
                        OperationsRelayPolicy.CAPABILITY_CANCEL_FLOW, "rejected", "");
        OperationsRemoteTaskPresentation.Presentation accepted =
                OperationsRemoteTaskPresentation.create(
                        OperationsRelayPolicy.CAPABILITY_CANCEL_FLOW, "accepted", "");

        assertTrue(completed.clearFlowCancelAvailability);
        assertTrue(rejected.clearFlowCancelAvailability);
        assertFalse(accepted.clearFlowCancelAvailability);
        assertEquals("当前检测未取消", rejected.state);
    }

    @Test
    public void acceptedRestartStatesRemainDistinctFromCompletion() {
        OperationsRemoteTaskPresentation.Presentation application =
                OperationsRemoteTaskPresentation.create(
                        OperationsRelayPolicy.CAPABILITY_RESTART_APPLICATION, "accepted", "");
        OperationsRemoteTaskPresentation.Presentation mqtt =
                OperationsRemoteTaskPresentation.create(
                        OperationsRelayPolicy.CAPABILITY_RESTART_MQTT, "accepted", "");

        assertEquals("ColorVision 重启已受理", application.state);
        assertEquals("MQTT 重启已受理", mqtt.state);
        assertFalse(application.details.contains("开始重启"));
        assertFalse(mqtt.details.contains("开始执行"));
    }

    @Test
    public void consentAndUnknownStatusesUseSafeBoundedFallbacks() {
        assertEquals("等待电脑本机确认",
                OperationsRemoteTaskPresentation.create(
                        OperationsRelayPolicy.CAPABILITY_REQUEST_DIAGNOSTICS,
                        "awaiting_local_consent",
                        "").state);
        assertEquals("尚无电脑签名回执",
                OperationsRemoteTaskPresentation.create(
                        OperationsRelayPolicy.CAPABILITY_SHOW_WINDOW, "expired", "").state);
        assertEquals("尚无电脑签名回执",
                OperationsRemoteTaskPresentation.create("unknown", "unexpected", "").state);
    }

    @Test
    public void remoteDiagnosticsNamesTheDesktopDecisionAndLanHandoff() {
        String diagnostic = OperationsRelayPolicy.CAPABILITY_REQUEST_DIAGNOSTICS;
        OperationsRemoteTaskPresentation.Presentation awaiting =
                OperationsRemoteTaskPresentation.create(diagnostic, "awaiting_local_consent", "");
        OperationsRemoteTaskPresentation.Presentation completed =
                OperationsRemoteTaskPresentation.create(diagnostic, "completed", "");

        assertTrue(awaiting.details.contains("局域网控制 → 本机确认"));
        assertTrue(awaiting.details.contains("查询回执"));
        assertEquals("诊断包已生成", completed.state);
        assertTrue(completed.details.contains("同一局域网"));
        assertEquals("诊断包生成失败", OperationsRemoteTaskPresentation.create(
                diagnostic, "failed", "").state);
        assertEquals("诊断请求已拒绝", OperationsRemoteTaskPresentation.create(
                diagnostic, "rejected", "").state);
    }

    @Test
    public void localWaitEndKeepsLastKnownProgressAndOffersReadOnlyRecheck() {
        OperationsRemoteTaskPresentation.Presentation queued =
                OperationsRemoteTaskPresentation.create(
                        OperationsRelayPolicy.CAPABILITY_SHOW_WINDOW, "queued", "", true);
        OperationsRemoteTaskPresentation.Presentation accepted =
                OperationsRemoteTaskPresentation.create(
                        OperationsRelayPolicy.CAPABILITY_RESTART_MQTT, "accepted", "", true);

        assertEquals("尚无电脑签名回执", queued.state);
        assertEquals("MQTT 重启已受理", accepted.state);
        assertTrue(queued.details.contains("本轮自动查询已结束"));
        assertTrue(accepted.details.contains("手动查询电脑签名回执"));
        assertFalse(queued.details.contains("已过期"));
    }

    private static void assertCompletedState(String capability, String expected) {
        OperationsRemoteTaskPresentation.Presentation result =
                OperationsRemoteTaskPresentation.create(capability, "completed", "");
        assertEquals(expected, result.state);
    }

    private static void assertFailedState(String capability, String expected) {
        OperationsRemoteTaskPresentation.Presentation result =
                OperationsRemoteTaskPresentation.create(capability, "rejected", "");
        assertEquals(expected, result.state);
    }
}
