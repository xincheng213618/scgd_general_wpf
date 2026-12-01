package com.colorvision.xcviewer;

final class PairingApprovalPresentation {
    private PairingApprovalPresentation() {
    }

    static String waitingState(int remainingSeconds) {
        return "第 2 步（共 2 步） · 等待电脑端批准\n自动检查剩余 "
                + PairingApprovalWaitPolicy.formatCountdown(remainingSeconds);
    }

    static String waitingDetails(String deviceName) {
        return desktopApproval(deviceName) + "\n\n手机正在自动检查批准状态，可以暂停后继续。";
    }

    static String pauseAction() {
        return "暂停自动检查";
    }

    static String retryAction() {
        return "继续检查";
    }

    static String pausedState() {
        return "自动检查已暂停";
    }

    static String timeoutDetails(String deviceName) {
        return "本机保留了上次配对的检查入口。点击“继续检查”可查询同一次配对。\n\n"
                + desktopApproval(deviceName);
    }

    static String networkFailureState() {
        return "暂时无法连接电脑";
    }

    static String networkFailureDetails(String deviceName) {
        return "本机保留了上次配对的检查入口。请确认两台设备连在同一可信网络，然后点击“继续检查”。\n\n"
                + desktopApproval(deviceName);
    }

    private static String desktopApproval(String deviceName) {
        return "在电脑端打开“局域网控制 → 设备管理”，找到待批准设备“"
                + displayDeviceName(deviceName) + "”，再点击“批准运维权限”。";
    }

    private static String displayDeviceName(String deviceName) {
        String value = deviceName == null ? "这台手机" : deviceName.trim();
        return value.isEmpty() ? "这台手机" : value;
    }
}
