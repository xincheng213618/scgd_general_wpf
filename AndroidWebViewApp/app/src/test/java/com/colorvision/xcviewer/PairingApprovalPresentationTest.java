package com.colorvision.xcviewer;

import org.junit.Test;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

public class PairingApprovalPresentationTest {
    @Test
    public void waitingCopyNamesTheExactDesktopApprovalPath() {
        String details = PairingApprovalPresentation.waitingDetails("Xiaomi 15");

        assertTrue(details.contains("局域网控制 → 设备管理"));
        assertTrue(details.contains("待批准设备"));
        assertTrue(details.contains("批准运维权限"));
        assertTrue(details.contains("Xiaomi 15"));
    }

    @Test
    public void countdownIsDescribedAsAutomaticCheckingNotClaimExpiry() {
        String state = PairingApprovalPresentation.waitingState(73);
        String details = PairingApprovalPresentation.waitingDetails("Phone");

        assertTrue(state.contains("自动检查剩余 01:13"));
        assertTrue(details.contains("可以暂停后继续"));
        assertFalse(details.contains("二维码已过期"));
    }

    @Test
    public void timeoutPreservesTheReadOnlyCheckWithoutAssumingSubmissionSucceeded() {
        String details = PairingApprovalPresentation.timeoutDetails("");

        assertTrue(details.contains("本机保留了上次配对的检查入口"));
        assertTrue(details.contains("继续检查"));
        assertTrue(details.contains("查询同一次配对"));
        assertTrue(details.contains("这台手机"));
    }

    @Test
    public void waitingActionsDistinguishPauseFromResumingTheSameCheck() {
        assertEquals("暂停自动检查", PairingApprovalPresentation.pauseAction());
        assertEquals("自动检查已暂停", PairingApprovalPresentation.pausedState());
        assertEquals("继续检查", PairingApprovalPresentation.retryAction());
    }

    @Test
    public void networkFailureKeepsTheCurrentCheckAndExplainsRecovery() {
        String details = PairingApprovalPresentation.networkFailureDetails("Pixel 8");

        assertEquals("暂时无法连接电脑", PairingApprovalPresentation.networkFailureState());
        assertTrue(details.contains("本机保留了上次配对的检查入口"));
        assertTrue(details.contains("同一可信网络"));
        assertTrue(details.contains("继续检查"));
        assertTrue(details.contains("Pixel 8"));
    }
}
