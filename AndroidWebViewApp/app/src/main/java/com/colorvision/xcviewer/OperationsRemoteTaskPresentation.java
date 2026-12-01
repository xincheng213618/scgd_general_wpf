package com.colorvision.xcviewer;

final class OperationsRemoteTaskPresentation {
    private static final String COMPLETED_DETAILS =
            "电脑签名回执确认本次请求已完成。刷新远程状态可读取最新脱敏摘要。";
    private static final String GENERIC_FAILURE_DETAILS =
            "电脑签名回执显示本次请求失败或被拒绝。可刷新远程状态核对当前情况。";
    private static final String WAIT_ENDED_DETAILS =
            "本轮自动查询已结束。可继续手动查询电脑签名回执。";

    private OperationsRemoteTaskPresentation() {
    }

    static String operationLabel(String capabilityId) {
        switch (capabilityId == null ? "" : capabilityId) {
            case OperationsRelayPolicy.CAPABILITY_SHOW_WINDOW:
                return "显示主窗口";
            case OperationsRelayPolicy.CAPABILITY_MINIMIZE_WINDOW:
                return "最小化主窗口";
            case OperationsRelayPolicy.CAPABILITY_RECOVER_MESSAGE_CHANNEL:
                return "恢复消息通道";
            case OperationsRelayPolicy.CAPABILITY_RESTART_MQTT:
                return "重启 MQTT";
            case OperationsRelayPolicy.CAPABILITY_CANCEL_FLOW:
                return "取消当前检测";
            case OperationsRelayPolicy.CAPABILITY_RESTART_APPLICATION:
                return "重启 ColorVision";
            case OperationsRelayPolicy.CAPABILITY_REQUEST_DIAGNOSTICS:
                return "请求远程诊断";
            case OperationsRelayPolicy.CAPABILITY_READ_FAILURE_EVIDENCE:
                return "读取崩溃与卡死线索";
            case OperationsRelayPolicy.CAPABILITY_CAPTURE_WINDOW_SNAPSHOT:
                return "采集主窗口快照";
            default:
                return "运维请求";
        }
    }

    static Presentation create(String capabilityId, String status, String formattedResult) {
        return create(capabilityId, status, formattedResult, false);
    }

    static Presentation create(
            String capabilityId, String status, String formattedResult, boolean pollingEnded) {
        switch (status == null ? "" : status) {
            case "completed":
                return completed(capabilityId, formattedResult);
            case "failed":
                return failed(capabilityId);
            case "rejected":
                if (OperationsRelayPolicy.CAPABILITY_REQUEST_DIAGNOSTICS.equals(capabilityId)) {
                    return new Presentation("诊断请求已拒绝",
                            "电脑签名回执确认这次申请被拒绝。", false);
                }
                return failed(capabilityId);
            case "awaiting_local_consent":
                return new Presentation(
                        "等待电脑本机确认",
                        "请现场人员在 Windows 端打开“局域网控制 → 本机确认”处理申请，再点击“查询回执”查看结果。",
                        false);
            case "accepted":
                return waiting(acceptedTitle(capabilityId),
                        "电脑已签名确认受理。执行结果以之后的电脑签名回执为准。", pollingEnded);
            case "received":
                return waiting("电脑已收到请求", "正在等待电脑签名确认执行结果。", pollingEnded);
            default:
                return waiting("尚无电脑签名回执",
                        "中继已返回请求编号。电脑接收与执行状态待签名回执确认。", pollingEnded);
        }
    }

    private static String acceptedTitle(String capabilityId) {
        if (OperationsRelayPolicy.CAPABILITY_RESTART_APPLICATION.equals(capabilityId)) {
            return "ColorVision 重启已受理";
        }
        if (OperationsRelayPolicy.CAPABILITY_RESTART_MQTT.equals(capabilityId)) {
            return "MQTT 重启已受理";
        }
        return "电脑已受理请求";
    }

    private static Presentation waiting(String state, String details, boolean pollingEnded) {
        return new Presentation(state,
                pollingEnded ? details + "\n\n" + WAIT_ENDED_DETAILS : details, false);
    }

    private static Presentation completed(String capabilityId, String formattedResult) {
        if (OperationsRelayPolicy.CAPABILITY_REQUEST_DIAGNOSTICS.equals(capabilityId)) {
            return new Presentation("诊断包已生成",
                    "电脑签名回执确认脱敏诊断包已生成。连接同一局域网后，点击“查看现场作业”核对可下载状态。",
                    false);
        }
        boolean clearsCancel = OperationsRelayPolicy.CAPABILITY_CANCEL_FLOW.equals(capabilityId);
        String state;
        if (OperationsRelayPolicy.CAPABILITY_SHOW_WINDOW.equals(capabilityId)) {
            state = "电脑主窗口已显示";
        } else if (OperationsRelayPolicy.CAPABILITY_MINIMIZE_WINDOW.equals(capabilityId)) {
            state = "电脑主窗口已最小化";
        } else if (OperationsRelayPolicy.CAPABILITY_RECOVER_MESSAGE_CHANNEL.equals(capabilityId)) {
            state = "电脑消息通道已就绪";
        } else if (OperationsRelayPolicy.CAPABILITY_RESTART_MQTT.equals(capabilityId)) {
            state = "MQTT 消息服务已远程重启";
        } else if (clearsCancel) {
            state = "已向当前检测发送取消请求";
        } else if (OperationsRelayPolicy.CAPABILITY_RESTART_APPLICATION.equals(capabilityId)) {
            state = "ColorVision 已远程重启并重新上线";
        } else if (OperationsRelayPolicy.CAPABILITY_READ_FAILURE_EVIDENCE.equals(capabilityId)) {
            state = "崩溃与卡死线索已刷新";
        } else if (OperationsRelayPolicy.CAPABILITY_CAPTURE_WINDOW_SNAPSHOT.equals(capabilityId)) {
            state = "远程主窗口快照已就绪";
        } else {
            state = "远程请求已完成";
        }

        String details;
        if (OperationsRelayPolicy.CAPABILITY_READ_FAILURE_EVIDENCE.equals(capabilityId)) {
            details = formattedResult == null ? "" : formattedResult;
        } else if (OperationsRelayPolicy.CAPABILITY_RESTART_MQTT.equals(capabilityId)) {
            details = "电脑已通过固定白名单完成服务重启，结果已写入运维审计。消息连接与检测设备可能仍在恢复，请刷新“消息”状态确认连接和订阅。";
        } else {
            details = COMPLETED_DETAILS;
        }
        return new Presentation(state, details, clearsCancel);
    }

    private static Presentation failed(String capabilityId) {
        boolean clearsCancel = OperationsRelayPolicy.CAPABILITY_CANCEL_FLOW.equals(capabilityId);
        if (OperationsRelayPolicy.CAPABILITY_RESTART_MQTT.equals(capabilityId)) {
            return new Presentation(
                    "MQTT 重启未确认成功",
                    "电脑报告本次 MQTT 重启失败或无法确认最终结果。可在“消息”状态核对当前服务与订阅。",
                    false);
        }
        if (OperationsRelayPolicy.CAPABILITY_READ_FAILURE_EVIDENCE.equals(capabilityId)) {
            return new Presentation(
                    "电脑暂无法读取聚合线索",
                    "电脑当前无法读取最近 7 天的有界崩溃、卡死与本机转储聚合线索。配对资料已保留，可刷新远程状态后重试。",
                    false);
        }
        if (OperationsRelayPolicy.CAPABILITY_CAPTURE_WINDOW_SNAPSHOT.equals(capabilityId)) {
            return new Presentation(
                    "电脑暂无法生成远程快照",
                    "电脑没有生成可端到端加密的 ColorVision 主窗口快照。固定站点不会接收未加密画面；可刷新远程状态后重新采集。",
                    false);
        }
        if (OperationsRelayPolicy.CAPABILITY_SHOW_WINDOW.equals(capabilityId)) {
            return new Presentation("电脑主窗口未显示", GENERIC_FAILURE_DETAILS, false);
        }
        if (OperationsRelayPolicy.CAPABILITY_MINIMIZE_WINDOW.equals(capabilityId)) {
            return new Presentation("电脑主窗口未最小化", GENERIC_FAILURE_DETAILS, false);
        }
        if (OperationsRelayPolicy.CAPABILITY_RECOVER_MESSAGE_CHANNEL.equals(capabilityId)) {
            return new Presentation(
                    "电脑消息通道未恢复",
                    "电脑未能恢复 ColorVision 当前消息连接与既有订阅。可刷新“消息”状态后重试；请求不会更改地址、Topic 或凭据。",
                    false);
        }
        if (clearsCancel) {
            return new Presentation(
                    "当前检测未取消",
                    "检测状态已变化、当前检测不可取消，或电脑拒绝了请求。手机不会选择、启动或取消其他检测。",
                    true);
        }
        if (OperationsRelayPolicy.CAPABILITY_RESTART_APPLICATION.equals(capabilityId)) {
            return new Presentation(
                    "ColorVision 重启未确认成功",
                    "电脑报告本次应用重启失败或无法确认最终结果。可刷新连接状态核对电脑是否在线。",
                    false);
        }
        if (OperationsRelayPolicy.CAPABILITY_REQUEST_DIAGNOSTICS.equals(capabilityId)) {
            return new Presentation(
                    "诊断包生成失败",
                    "电脑签名回执报告生成失败。请联系现场人员核对情况。",
                    false);
        }
        return new Presentation("电脑端未执行远程请求", GENERIC_FAILURE_DETAILS, clearsCancel);
    }

    static final class Presentation {
        final String state;
        final String details;
        final boolean clearFlowCancelAvailability;

        Presentation(String state, String details, boolean clearFlowCancelAvailability) {
            this.state = state;
            this.details = details;
            this.clearFlowCancelAvailability = clearFlowCancelAvailability;
        }
    }
}
