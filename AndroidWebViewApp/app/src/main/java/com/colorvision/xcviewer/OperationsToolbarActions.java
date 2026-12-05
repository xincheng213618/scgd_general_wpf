package com.colorvision.xcviewer;

final class OperationsToolbarActions implements OperationsActivityLayout.Callbacks {
    private final OperationsActivityLayout layout;
    private final OperationsShellNavigator navigator;
    private final OperationsShellNavigationView navigation;
    private final OperationsCapabilityPage details;
    private final OperationsProblemCenterController problems;
    private final OperationsToolboxController toolbox;
    private final OperationsOverviewSession overview;
    private final Runnable up;
    private final Runnable openConnections;

    OperationsToolbarActions(OperationsActivityLayout layout, OperationsShellNavigator navigator,
            OperationsShellNavigationView navigation, OperationsCapabilityPage details,
            OperationsProblemCenterController problems, OperationsToolboxController toolbox,
            OperationsOverviewSession overview, Runnable up, Runnable openConnections) {
        this.layout = layout;
        this.navigator = navigator;
        this.navigation = navigation;
        this.details = details;
        this.problems = problems;
        this.toolbox = toolbox;
        this.overview = overview;
        this.up = up;
        this.openConnections = openConnections;
    }

    @Override
    public void onScroll(int scrollY) {
        navigation.rememberScroll(navigator.destination(), scrollY);
    }

    @Override
    public void navigateUp() {
        up.run();
    }

    @Override
    public void manageTarget() {
        navigator.setConnectionsParent(OperationsInPageNavigationPolicy.targetManagementParentDestination(
                navigator.destination(), navigator.detailParent(), navigator.connectionsParent()));
        openConnections.run();
    }

    @Override
    public void refreshFromMenu() {
        String destination = navigator.destination();
        if (OperationsDestinationState.CAPABILITY_DETAIL.equals(destination) && !details.path().isEmpty()) {
            details.refreshDetail();
        } else if (onProblems()) {
            problems.refresh();
        } else if (OperationsDestinationState.TOOLS.equals(destination)) {
            toolbox.refresh();
        } else {
            overview.requestRefresh();
        }
    }

    @Override
    public void pullRefresh() {
        if (onProblems()) {
            layout.dashboardRefresh.setRefreshing(false);
        }
        accessibilityRefresh();
    }

    @Override
    public boolean allowsPullRefresh() {
        return overview.summaryVisible() || onProblems();
    }

    @Override
    public boolean accessibilityRefresh() {
        return onProblems() ? problems.refresh() : overview.requestRefresh();
    }

    private boolean onProblems() {
        return OperationsDestinationState.TRIAGE.equals(navigator.destination());
    }
}
