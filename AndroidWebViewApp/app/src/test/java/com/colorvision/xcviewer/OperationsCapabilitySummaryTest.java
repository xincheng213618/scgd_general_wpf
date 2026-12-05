package com.colorvision.xcviewer;

import org.json.JSONException;
import org.json.JSONObject;
import org.junit.Test;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

public class OperationsCapabilitySummaryTest {
    @Test
    public void applicationSummaryAcceptsRawPayloadAndDirectResponseEnvelope() throws JSONException {
        JSONObject payload = new JSONObject()
                .put("version", "1.4.18")
                .put("uptimeSeconds", 3900)
                .put("process", new JSONObject().put("memoryMb", 512.36)
                        .put("path", "private-executable-path"))
                .put("mainWindow", new JSONObject().put("exists", true)
                        .put("isVisible", false).put("state", "Minimized"))
                .put("secureOperations", new JSONObject().put("isRunning", true)
                        .put("pairedDeviceCount", 2).put("relayConfigured", true));
        String path = OperationsCapabilitySummary.PATH_APPLICATION;

        String expected = "ColorVision 1.4.18 · 运行 1 小时 5 分钟 · 窗口 未显示/已最小化"
                + " · 内存 512.4 MB\n后台连接 持续 · 已配对 2 台 · 中继 未启动";
        assertEquals(expected, OperationsCapabilitySummary.format(path, payload));
        assertEquals(expected, OperationsCapabilitySummary.format(path,
                new JSONObject().put("data", payload).put("error", "ignored-envelope-value")));
    }

    @Test
    public void knownCapabilityKeepsItsReadOnlySummaryInsteadOfDumpingTheResponse()
            throws JSONException {
        JSONObject payload = new JSONObject().put("available", true).put("state", "degraded")
                .put("connected", true).put("activeSubscriptionCount", 1)
                .put("registeredSubscriptionCount", 2).put("topic", "private-topic");

        String path = OperationsCapabilitySummary.PATH_MESSAGE_CHANNEL;
        String result = OperationsCapabilitySummary.format(path, new JSONObject().put("data", payload));

        assertEquals("消息通道健康已刷新", OperationsCapabilitySummary.heading(path));
        assertTrue(result.startsWith("已连接 · 订阅未完全恢复\n连接：已建立\n订阅：1/2 · 未就绪"));
        assertTrue(result.contains("只显示 ColorVision 客户端的规范化连接状态"));
        assertFalse(result.contains("private-topic"));
    }

    @Test
    public void sharedDiagnosticRetainsAllBoundedSectionsWithoutExtraFields() throws JSONException {
        JSONObject empty = new JSONObject();
        JSONObject connection = new JSONObject().put("applicationVersion", "1.4.18")
                .put("hostname", "private-computer-name");

        String text = OperationsDiagnosticSummary.shareText(
                connection, empty, empty, empty, empty, empty, empty);

        assertTrue(text.startsWith("ColorVision 安全诊断摘要\n电脑版本：1.4.18"));
        assertTrue(text.contains("\n\n当前检测状态\n流程运行时尚未就绪。"));
        assertTrue(text.contains("\n\n进程性能快照\nCPU：0.0%"));
        assertTrue(text.contains("\n\n消息通道健康\n当前无法读取 ColorVision 消息通道状态。"));
        assertTrue(text.contains("\n\n检测设备状态\n当前无法读取检测设备运行状态汇总。"));
        assertTrue(text.contains("当前没有可读取的应用日志摘要"));
        assertFalse(text.contains("private-computer-name"));
    }
}
