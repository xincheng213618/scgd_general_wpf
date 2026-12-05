package com.colorvision.xcviewer;

final class OperationsDashboardRefreshPolicy {
    enum Decision {
        REJECT,
        JOIN,
        START
    }

    private OperationsDashboardRefreshPolicy() {
    }

    static boolean showsToolbarAction(
            boolean hasOperationsProfile,
            boolean dashboardVisible,
            boolean showingDashboardSummary,
            boolean connectionRecoveryVisible,
            boolean hasOperationsClient) {
        return hasOperationsProfile
                && dashboardVisible
                && showingDashboardSummary
                && !connectionRecoveryVisible
                && hasOperationsClient;
    }

    static boolean toolbarActionEnabled(
            boolean toolbarActionVisible, boolean manualRefreshInFlight) {
        return toolbarActionVisible && !manualRefreshInFlight;
    }

    static boolean showsToolboxAction(
            boolean hasOperationsProfile,
            boolean dashboardVisible,
            boolean toolboxDestination,
            boolean connectionRecoveryVisible,
            boolean hasTransportClient) {
        return hasOperationsProfile
                && dashboardVisible
                && toolboxDestination
                && !connectionRecoveryVisible
                && hasTransportClient;
    }

    static boolean showsProblemCenterAction(
            boolean hasOperationsProfile,
            boolean dashboardVisible,
            boolean problemCenterDestination,
            boolean connectionRecoveryVisible,
            boolean hasOperationsClient) {
        return hasOperationsProfile
                && dashboardVisible
                && problemCenterDestination
                && !connectionRecoveryVisible
                && hasOperationsClient;
    }

    static boolean showsDetailAction(
            boolean hasOperationsProfile,
            boolean dashboardVisible,
            boolean detailDestination,
            boolean connectionRecoveryVisible,
            boolean hasOperationsClient,
            String detailPath) {
        return hasOperationsProfile
                && dashboardVisible
                && detailDestination
                && !connectionRecoveryVisible
                && hasOperationsClient
                && detailPath != null
                && !detailPath.isEmpty();
    }

    static Decision decide(
            boolean activityResumed,
            boolean dashboardVisible,
            boolean showingDashboardSummary,
            boolean hasOperationsProfile,
            boolean hasOperationsClient,
            boolean requestInFlight) {
        if (!activityResumed || !dashboardVisible || !showingDashboardSummary
                || !hasOperationsProfile || !hasOperationsClient) {
            return Decision.REJECT;
        }
        return requestInFlight ? Decision.JOIN : Decision.START;
    }

    static String completionMessage(
            boolean success,
            boolean summaryAvailable,
            boolean relay,
            boolean hostFresh) {
        if (!success) {
            return "刷新失败 · 连接仍不可达";
        }
        if (relay && !hostFresh) {
            return "固定中继可达 · 等待电脑更新签名状态";
        }
        if (!summaryAvailable) {
            return "刷新未完成 · 实时摘要不可用";
        }
        if (!relay) {
            return "刷新完成 · 现场直连";
        }
        return "刷新完成 · 电脑在线";
    }
}
