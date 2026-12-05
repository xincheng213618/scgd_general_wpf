package com.colorvision.xcviewer;

final class OperationsConnectionOverview {
    private OperationsConnectionOverview() {
    }

    static String pageStatus(OperationsConnectionOverviewProbe.Result result) {
        if (result == null
                || result.channel == OperationsConnectionOverviewProbe.Channel.CHECKING) {
            return "正在确认安全连接…";
        }
        if (result.channel == OperationsConnectionOverviewProbe.Channel.DIRECT) {
            return "安全连接可用 · 现场直连";
        }
        if (result.channel == OperationsConnectionOverviewProbe.Channel.RELAY) {
            return result.relayHostFresh
                    ? "安全连接可用 · 固定中继"
                    : "固定中继可达 · 等待电脑更新签名状态";
        }
        return "需要处理 · 两种连接均不可达";
    }

    static String summary(
            String activeProfileLabel,
            String preferredChannel,
            OperationsConnectionOverviewProbe.Result result,
            int profileCount,
            int maximumProfiles) {
        String value = "当前电脑 " + safe(activeProfileLabel, "未命名电脑")
                + "\n当前通道 " + activeChannelLabel(result)
                + " · 首选 " + safe(preferredChannel, "正在确认")
                + "\n已配对电脑 " + Math.max(0, profileCount)
                + " / " + Math.max(0, maximumProfiles);
        if (result != null
                && result.channel == OperationsConnectionOverviewProbe.Channel.UNAVAILABLE) {
            return value + "\n配对资料已保留 · 请运行连接自检";
        }
        return value;
    }

    static boolean showsFleetTools(int profileCount) {
        return profileCount > 1;
    }

    static String connectionNote() {
        return "现场直连固定电脑的 HTTPS 证书。固定中继核验电脑签名，使用应用内置地址。"
                + "首选通道不可用时会尝试另一条通道，恢复后自动切回。";
    }

    static String removalNote() {
        return "仅当不再使用当前电脑时移除。此操作会删除手机中的独立密钥、"
                + "证书指纹、时间线和最近任务；其他电脑不受影响。";
    }

    static String activeChannelLabel(OperationsConnectionOverviewProbe.Result result) {
        if (result == null
                || result.channel == OperationsConnectionOverviewProbe.Channel.CHECKING) {
            return "正在确认";
        }
        if (result.channel == OperationsConnectionOverviewProbe.Channel.DIRECT) {
            return "现场直连";
        }
        if (result.channel == OperationsConnectionOverviewProbe.Channel.RELAY) {
            return result.relayHostFresh ? "固定中继" : "固定中继（签名状态已过期）";
        }
        return "暂不可达";
    }

    private static String safe(String value, String fallback) {
        return value == null || value.trim().isEmpty() ? fallback : value.trim();
    }
}
