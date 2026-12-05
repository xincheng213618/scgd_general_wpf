package com.colorvision.xcviewer;

import static com.colorvision.xcviewer.OperationsCapabilitySummary.PATH_APPLICATION;
import static com.colorvision.xcviewer.OperationsCapabilitySummary.PATH_AUDIT;
import static com.colorvision.xcviewer.OperationsCapabilitySummary.PATH_FAILURE_EVIDENCE;
import static com.colorvision.xcviewer.OperationsCapabilitySummary.PATH_RECENT_EVENTS;
import static com.colorvision.xcviewer.OperationsCapabilitySummary.PATH_SERVICE_HEALTH;
import static com.colorvision.xcviewer.OperationsRemoteToolboxPresentation.ACTION_RECENT_REMOTE_TASK;
import static com.colorvision.xcviewer.OperationsToolboxPresentation.ACTION_AUDIT;
import static com.colorvision.xcviewer.OperationsToolboxPresentation.ACTION_CANCEL_FLOW;
import static com.colorvision.xcviewer.OperationsToolboxPresentation.ACTION_CONNECTION_CHECK;
import static com.colorvision.xcviewer.OperationsToolboxPresentation.ACTION_CREATE_DIAGNOSTIC;
import static com.colorvision.xcviewer.OperationsToolboxPresentation.ACTION_CREATE_SNAPSHOT;
import static com.colorvision.xcviewer.OperationsToolboxPresentation.ACTION_DEPLOYMENT;
import static com.colorvision.xcviewer.OperationsToolboxPresentation.ACTION_DEVICE_HEALTH;
import static com.colorvision.xcviewer.OperationsToolboxPresentation.ACTION_FAILURES;
import static com.colorvision.xcviewer.OperationsToolboxPresentation.ACTION_JOBS;
import static com.colorvision.xcviewer.OperationsToolboxPresentation.ACTION_LIVE_MONITOR;
import static com.colorvision.xcviewer.OperationsToolboxPresentation.ACTION_MINIMIZE_WINDOW;
import static com.colorvision.xcviewer.OperationsToolboxPresentation.ACTION_RECENT_EVENTS;
import static com.colorvision.xcviewer.OperationsToolboxPresentation.ACTION_RECOVER_MESSAGE;
import static com.colorvision.xcviewer.OperationsToolboxPresentation.ACTION_RESTART_APPLICATION;
import static com.colorvision.xcviewer.OperationsToolboxPresentation.ACTION_RESTART_MQTT;
import static com.colorvision.xcviewer.OperationsToolboxPresentation.ACTION_SERVICES_HEALTH;
import static com.colorvision.xcviewer.OperationsToolboxPresentation.ACTION_SHARE_SUMMARY;
import static com.colorvision.xcviewer.OperationsToolboxPresentation.ACTION_SHOW_WINDOW;
import static com.colorvision.xcviewer.OperationsToolboxPresentation.ACTION_SUPPORT;
import static com.colorvision.xcviewer.OperationsToolboxPresentation.ACTION_TIMELINE;

import android.content.Intent;
import android.os.Build;
import android.os.Bundle;
import android.view.View;
import android.widget.Button;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;

import androidx.activity.OnBackPressedCallback;
import androidx.appcompat.app.AppCompatActivity;
import androidx.core.view.ViewCompat;
import androidx.core.view.WindowCompat;

import com.google.android.material.dialog.MaterialAlertDialogBuilder;
import com.google.android.material.navigation.NavigationBarView;
import com.google.android.material.snackbar.Snackbar;

import org.json.JSONObject;

import java.util.EnumMap;
import java.util.HashMap;
import java.util.Map;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

public class OperationsActivity extends AppCompatActivity {
    public static final String EXTRA_PAIRING_PAYLOAD = OperationsPairingScan.EXTRA_PAIRING_PAYLOAD;
    static final String EXTRA_OPEN_DESTINATION = OperationsTargetCoordinator.EXTRA_OPEN_DESTINATION;
    static final String EXTRA_SELECT_HOST_ID = OperationsTargetCoordinator.EXTRA_SELECT_HOST_ID;
    static final String EXTRA_ATTENTION_FOCUS = OperationsTargetCoordinator.EXTRA_ATTENTION_FOCUS;
    static final String EXTRA_RETURN_TO_SETTINGS = OperationsTargetCoordinator.EXTRA_RETURN_TO_SETTINGS;
    private static final String STATE_REQUESTED_DESTINATION = "operations_requested_destination";
    private static final String STATE_ATTENTION_FOCUS = "operations_attention_focus";
    private static final String STATE_PAIRING_CHECK_DEADLINE = "operations_pairing_check_deadline";
    private static final int REQUEST_QR_SCAN = 2406;

    private boolean activityResumed;
    private OperationsShellNavigator navigator;
    private OperationsSurfaceRoutes surfaceRoutes;
    private OperationsShellNavigationView navigationView;
    private final ExecutorService executor = Executors.newSingleThreadExecutor();
    private final OperationsApplicationRestartController applicationRestart =
            new OperationsApplicationRestartController();
    private OperationsManualFleetCheckController manualFleetCheck;
    private OperationsProblemCenterController problemCenter;
    private OperationsTriageDetailReviewController triageDetailReview;
    private OperationsTargetCoordinator targets;
    private AppPreferences preferences;
    private OperationsPairingController pairing;
    private OperationsPairingScan pairingScan;
    private OperationsSupportController support;
    private OperationsCapabilityPage capabilityPage;
    private OperationsRemoteMonitorPage remoteMonitorPage;
    private OperationsCapabilityDetailsView capabilityDetails;
    private OperationsLiveMonitorController liveMonitor;
    private OperationsToolboxController toolbox;
    private OperationsMaintenanceController maintenance;
    private OperationsWorkstationController workstation;
    private OperationsDirectJobsController directJobs;
    private OperationsEvidenceStore evidenceStore;
    private OperationsEvidenceActions evidenceActions;
    private OperationsEvidenceView evidenceView;
    private ThemeManager themeManager;
    private OperationsDashboardUi dashboardUi;
    private OperationsForegroundConnectionController connection;
    private JSONObject lastRelaySnapshotResponse;
    private OperationsActivityLayout layout;
    private OperationsPageChrome chrome;
    private OperationsConnectionView connectionView;
    private OperationsComputerManagementController computerManagement;
    private OperationsWatchHistoryView watchHistory;
    private OperationsDashboardController dashboard;
    private OperationsOverviewSession overview;
    private final OperationsMonitorAlertSource monitorAlertSource = new OperationsMonitorAlertSource();
    private boolean dashboardVisible;
    private volatile boolean remoteDashboard;
    private boolean showingDashboardSummary;
    private boolean connectionRecoveryVisible;
    private int remoteSnapshotPageGeneration;
    private OperationsDeviceHealthController deviceHealth;
    private int connectionRequestGeneration;
    private OperationsRemoteActions remoteActions;
    private OperationsProblemBadgeController problemBadge;
    private OperationsSettingsPage settingsPage;

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        WindowCompat.setDecorFitsSystemWindows(getWindow(), false);
        preferences = new AppPreferences(this);
        connection = createForegroundConnectionController();
        liveMonitor = new OperationsLiveMonitorController(preferences, executor,
                monitorAlertSource::enrich, this::reconnectFromToolPage,
                this::shareSafeText);
        toolbox = createToolboxController();
        evidenceStore = new OperationsEvidenceStore(this);
        themeManager = new ThemeManager(this, preferences);
        themeManager.applySystemBars(this);
        navigator = createNavigator();
        surfaceRoutes = createSurfaceRoutes();
        navigationView = new OperationsShellNavigationView(navigator);
        problemBadge = new OperationsProblemBadgeController(this, preferences, executor, new ProblemBadgeHost());
        targets = new OperationsTargetCoordinator(this, preferences, connection, navigator, new TargetHost());
        targets.accept(getIntent());
        boolean restoring = savedInstanceState != null;
        if (restoring) {
            navigator.restoreState(savedInstanceState);
            navigationView.restoreState(savedInstanceState);
            targets.restoreAttentionFocus(savedInstanceState.getString(STATE_ATTENTION_FOCUS));
            connection.restoreDestinations(
                    savedInstanceState.getString(STATE_REQUESTED_DESTINATION, ""), navigator.destination());
        }
        createView();
        installInPageBackNavigation();

        String rawPairing = OperationsPairingScan.consumeLaunchPayload(getIntent());
        boolean hasPairingPayload = rawPairing != null && !rawPairing.isEmpty();
        if (OperationsDestinationState.shouldSubmitPairingAutomatically(
                restoring, hasPairingPayload)) {
            pairing.begin(rawPairing);
        } else {
            targets.openStartupRequest(restoring, restoring ? savedInstanceState.getLong(STATE_PAIRING_CHECK_DEADLINE) : 0L);
        }
    }

    private void createView() {
        boolean navigationRail = AppResponsiveLayout.usesNavigationRail(
                getResources().getConfiguration().screenWidthDp);
        NavigationBarView navigation = navigationView.createBar(this, themeManager, navigationRail);
        problemBadge.attach(navigation);
        layout = new OperationsActivityLayout(this, themeManager, navigation, navigationRail);
        chrome = new OperationsPageChrome(this, layout, preferences);
        navigationView.setDashboardScroll(layout.dashboardScroll);
        dashboardUi = new OperationsDashboardUi(this, themeManager, layout.actions);
        connectionView = new OperationsConnectionView(layout, dashboardUi, new ConnectionRoutes());
        pairing = new OperationsPairingController(
                preferences, new PairingHost(), new OperationsPairingView(this, layout, dashboardUi));
        pairingScan = new OperationsPairingScan(
                this, preferences, REQUEST_QR_SCAN, "已取消添加电脑", pairing::begin);
        computerManagement = new OperationsComputerManagementController(this, preferences, themeManager,
                connection, dashboardUi, layout.actions, layout.state, layout.details, layout.progress,
                new ComputerManagementHost());
        watchHistory = new OperationsWatchHistoryView(this, preferences, themeManager,
                dashboardUi, layout.actions, layout.state, layout.details, new WatchHistoryHost());
        manualFleetCheck = new OperationsManualFleetCheckController(this, preferences, new ManualFleetCheckHost());
        problemCenter = new OperationsProblemCenterController(this, preferences, themeManager, layout,
                dashboardUi, navigationView, problemBadge, new ProblemCenterHost());
        triageDetailReview = new OperationsTriageDetailReviewController(this, preferences, executor, layout,
                dashboardUi, problemCenter, problemBadge, new TriageDetailReviewHost());
        deviceHealth = new OperationsDeviceHealthController(
                this, preferences, themeManager, layout, executor, triageDetailReview, new DeviceHealthHost());
        dashboard = new OperationsDashboardController(preferences, layout, dashboardUi,
                monitorAlertSource, themeManager, executor, new DashboardHost());
        overview = new OperationsOverviewSession(preferences, layout, connection, dashboard, new OverviewHost());
        capabilityDetails = new OperationsCapabilityDetailsView(
                this, themeManager, layout, this::addTriageDetailReviewAction);
        remoteMonitorPage = new OperationsRemoteMonitorPage(layout, dashboardUi, capabilityDetails,
                new OperationsSignedMonitorReader(preferences, executor), new RemoteMonitorHost());
        settingsPage = new OperationsSettingsPage(this, preferences, themeManager, layout, new SettingsHost());
        evidenceView = new OperationsEvidenceView(this, layout);
        evidenceActions = new OperationsEvidenceActions(
                preferences, executor, evidenceStore, evidenceView, new EvidenceHost());
        OperationsLocalPageActions localPageActions = new LocalPageActions();
        support = new OperationsSupportController(preferences, executor,
                new OperationsSupportView(this, layout, localPageActions));
        directJobs = new OperationsDirectJobsController(preferences, executor,
                new OperationsDirectJobsView(this, layout, localPageActions, evidenceActions,
                        () -> dashboardVisible && OperationsDestinationState.JOBS.equals(navigator.destination())
                                && !isFinishing() && !isDestroyed()));
        remoteActions = new OperationsRemoteActions(this, preferences, layout, dashboardUi,
                evidenceStore, evidenceView, evidenceActions, new RemoteActionsNavigation());
        ActionHost actionHost = new ActionHost();
        OperationsActionView actionView = new OperationsActionView(
                this, layout.title, layout.state, layout.details, layout.progress, layout.snackbarHost, layout.actions);
        maintenance = new OperationsMaintenanceController(this, preferences, executor, applicationRestart,
                actionView, actionHost);
        capabilityPage = new OperationsCapabilityPage(layout, capabilityDetails,
                new OperationsCapabilityReader(preferences, executor), dashboard, maintenance, new CapabilityHost());
        workstation = new OperationsWorkstationController(
                preferences, executor, actionView, liveMonitor, actionHost);
        layout.bindCallbacks(new OperationsToolbarActions(layout, navigator, navigationView, capabilityPage,
                problemCenter, toolbox, overview, this::navigateUpWithinOperations, this::showConnectionPreference));
        refreshDetailsCardVisibility();
        setContentView(layout.shell);
        ViewCompat.requestApplyInsets(layout.shell);
        refreshOperationsTargetPresentation();
    }

    private OperationsShellNavigator createNavigator() {
        Map<String, Runnable> routes = new HashMap<>();
        routes.put(OperationsDestinationState.OVERVIEW, this::showCurrentDashboard);
        routes.put(OperationsDestinationState.TRIAGE, this::showProblemCenter);
        routes.put(OperationsDestinationState.TOOLS, this::showOperationsToolboxPage);
        routes.put(OperationsDestinationState.SETTINGS, this::showSettingsPage);
        routes.put(OperationsDestinationState.CONNECTIONS, this::showConnectionPreference);
        routes.put(OperationsDestinationState.CONNECTION_CHECK, this::runConnectionSelfCheck);
        routes.put(OperationsDestinationState.HISTORY, this::showOperationsWatchHistory);
        routes.put(OperationsDestinationState.FLEET_ALL, () -> showFleetTimeline(false));
        routes.put(OperationsDestinationState.FLEET_ISSUES, () -> showFleetTimeline(true));
        routes.put(OperationsDestinationState.JOBS, this::showJobs);
        routes.put(OperationsDestinationState.SUPPORT, this::showSupportCenter);
        routes.put(OperationsDestinationState.LIVE_MONITOR, this::showLiveMonitor);
        return new OperationsShellNavigator(preferences, connection,
                () -> new OperationsShellNavigator.Visibility(
                        dashboardVisible, showingDashboardSummary, connectionRecoveryVisible),
                routes, this::openExistingProfile, () -> setDashboardVisible(true), () -> pairing.returnFromPage(),
                () -> AppScreenMotion.beginContentTransition(layout.dashboardContent, AppScreenMotion.DIRECTION_BACKWARD));
    }

    private void updateProblemNavigationFromMonitor(JSONObject monitor, boolean relay, boolean hostFresh) {
        problemBadge.observeMonitor(monitor, relay, hostFresh);
    }

    private final class ProblemBadgeHost implements OperationsProblemBadgeController.Host {
        @Override
        public OperationsForegroundConnectionController.Binding binding() {
            return connection.binding();
        }

        @Override
        public boolean isRelay() {
            return remoteDashboard;
        }

        @Override
        public boolean isProblemCenterRefreshing() {
            return problemCenter.isRefreshing();
        }
    }

    private void installInPageBackNavigation() {
        getOnBackPressedDispatcher().addCallback(this, new OnBackPressedCallback(true) {
            @Override
            public void handleOnBackPressed() {
                if (!navigator.back()) {
                    setEnabled(false);
                    getOnBackPressedDispatcher().onBackPressed();
                }
            }
        });
    }


    private String operationsDetailBackLabel() {
        return navigator.detailBackLabel();
    }

    private void returnFromOperationsDetail() {
        navigator.returnFromDetail();
    }

    private boolean navigateUpWithinOperations() {
        return navigator.navigateUp();
    }


    private void openMainTab(int tab) {
        connection.cancelPageRead();
        Intent intent = new Intent(this, MainActivity.class);
        intent.putExtra(MainActivity.EXTRA_START_TAB, tab);
        intent.putExtra(MainActivity.EXTRA_FROM_OPERATIONS, true);
        intent.addFlags(Intent.FLAG_ACTIVITY_CLEAR_TOP | Intent.FLAG_ACTIVITY_SINGLE_TOP);
        AppScreenMotion.startForward(this, intent);
    }



    private void showSettingsPage() {
        cancelDashboardRefresh();
        leaveSupportCenter();
        leaveLiveMonitor();
        setCurrentDestination(OperationsDestinationState.SETTINGS);
        setConnectionRecoveryVisible(false);
        settingsPage.open(navigationView.scrollY(OperationsDestinationState.SETTINGS));
        navigator.setDetailParent(OperationsDestinationState.OVERVIEW);
        navigator.setConnectionsParent(OperationsDestinationState.OVERVIEW);
        syncTopLevelNavigation();
        setDashboardVisible(true);
        setShowingDashboardSummary(false);
        layout.title.setTitle("设置");
        layout.progress.setVisibility(View.GONE);
        scheduleConnectionHeartbeat();
    }

    private final class SettingsHost implements OperationsSettingsPage.Host {
        @Override
        public boolean isVisible() {
            return OperationsDestinationState.SETTINGS.equals(navigator.destination())
                    && !isFinishing() && !isDestroyed();
        }

        @Override
        public void openConnections() {
            navigator.setConnectionsParent(OperationsDestinationState.SETTINGS);
            showConnectionPreference();
        }

        @Override
        public void addComputer() {
            pairingScan.start();
        }

        @Override
        public void continuePairing() {
            pairing.openPending(false, 0L);
        }

        @Override
        public void openWatchHistory() {
            navigator.setDetailParent(OperationsDestinationState.SETTINGS);
            showOperationsWatchHistory();
        }

        @Override
        public void rememberScroll(int scrollY) {
            navigationView.rememberScroll(OperationsDestinationState.SETTINGS, scrollY);
        }

        @Override
        public void onRebuilt(ScrollView scroll, int scrollY) {
            navigationView.setSettingsScroll(scroll);
            navigationView.restoreScroll(OperationsDestinationState.SETTINGS, scrollY);
        }

        @Override
        public void onUpdateFinished() {
            refreshOperationsTargetPresentation();
        }
    }

    private final class PairingHost implements OperationsPairingController.Host {
        @Override
        public void enterPage() {
            if (!OperationsDestinationState.PAIRING.equals(navigator.destination())) {
                navigator.setPairingParent(OperationsInPageNavigationPolicy.normalizeConnectionsParent(
                        navigator.destination()));
            }
            connectionRequestGeneration++;
            problemBadge.cancelDirectRead(false);
            setCurrentDestination(OperationsDestinationState.PAIRING);
            connection.restoreDestination("");
            cancelDashboardRefresh();
            setConnectionRecoveryVisible(false);
            setShowingDashboardSummary(false);
            leaveSupportCenter();
            leaveLiveMonitor();
            setDashboardVisible(false);
            scrollDashboardToTop();
        }

        @Override
        public boolean isPageVisible() {
            return OperationsDestinationState.PAIRING.equals(navigator.destination())
                    && !isFinishing() && !isDestroyed();
        }

        @Override
        public void scan() {
            pairingScan.start();
        }

        @Override
        public void showHelp() {
            pairingScan.showHelp();
        }

        @Override
        public String returnLabel() {
            return OperationsDestinationState.SETTINGS.equals(navigator.pairingParent())
                    || !preferences.hasOperationsProfile() ? "返回设置" : "返回电脑与连接";
        }

        @Override
        public void returnFromPage() {
            if (OperationsDestinationState.SETTINGS.equals(navigator.pairingParent())) {
                showSettingsPage();
            } else if (preferences.hasOperationsProfile()) {
                showConnectionPreference();
            } else {
                openMainTab(MainActivity.TAB_SETTINGS);
            }
        }

        @Override
        public void onPaired(boolean existingProfile, String hostId) {
            resetOperationsClientsForProfileChange();
            OperationsWatchService.restartForProfileChange(OperationsActivity.this);
            try {
                connection.bind(preferences.activeOperationsProfile());
                overview.openDirect(null, null);
                showPairingSuccessFeedback(existingProfile, hostId);
            } catch (Exception ex) {
                openExistingProfile();
            }
        }

    }

    private void openExistingProfile() {
        connection.prepareOpen();
        connectionRequestGeneration++;
        problemBadge.cancelDirectRead(false);
        scrollDashboardToTop();
        setShowingDashboardSummary(false);
        setBusy("正在连接已配对的 ColorVision 主机…");
        connectionView.showOpening(OperationsDestinationState.SETTINGS.equals(navigator.destination()));
        connection.open(true, true);
    }

    private OperationsForegroundConnectionController createForegroundConnectionController() {
        return new OperationsForegroundConnectionController(this, preferences, this::runOnUiThread,
                this::runConnectionHeartbeat, new OperationsForegroundConnectionController.Host() {
            @Override
            public boolean canDeliver() {
                return !isFinishing() && !isDestroyed();
            }

            @Override
            public void onBindingChanged() {
                lastRelaySnapshotResponse = null;
            }

            @Override
            public void onForegroundStopped() {
                connectionView.finishOpening();
            }

            @Override
            public void onProfileUnavailable(OperationsProfileRegistry.Profile profile) {
                if (profile != null && profile.revoked) {
                    showKnownRevokedProfile(profile.hostId);
                } else {
                    showError("尚未安全配对", "请返回并扫描电脑端的现场运维配对码。", null);
                }
            }

            @Override
            public void onPairingChanged() {
                reconnectAfterOperationsTargetChange();
            }

            @Override
            public void onDirect(JSONObject response, boolean readApplication, boolean hasApplicationResponse) {
                overview.onDirect(response, readApplication, hasApplicationResponse);
            }

            @Override
            public void onRelay(JSONObject response, boolean opening) {
                overview.onRelay(response, opening);
            }

            @Override
            public void onRevoked(OperationsProfileRegistry.Profile profile) {
                cancelDashboardRefresh();
                revokeConnectedProfile(profile);
            }

            @Override
            public void onProbeFailed(Exception directFailure, Exception relayFailure) {
                overview.finishRefresh(OperationsDashboardRefreshPolicy.completionMessage(
                        false, false, false, false));
                showExistingProfileFailure(directFailure, relayFailure);
            }
        });
    }


    private void showConnectionPreference() {
        enterComputerManagementPage(OperationsDestinationState.CONNECTIONS, "电脑与连接", true);
        refreshOperationsTargetPresentation();
        setConnectionRecoveryVisible(false);
        computerManagement.showOverview();
    }

    private void enterComputerManagementPage(String destination, String heading, boolean checking) {
        setCurrentDestination(destination);
        scrollDashboardToTop();
        setShowingDashboardSummary(false);
        leaveSupportCenter();
        leaveLiveMonitor();
        setDashboardVisible(true);
        layout.progress.setVisibility(checking ? View.VISIBLE : View.GONE);
        layout.title.setTitle(heading);
    }

    private final class ComputerManagementHost implements OperationsComputerManagementController.Host {
        @Override public Button primaryButton(String label, View.OnClickListener listener) {
            return dashboardPrimaryButton(label, listener);
        }
        @Override public boolean attentionRemindersAvailable() {
            return OperationsActivity.this.attentionRemindersAvailable();
        }
        @Override public void reopenOverview() {
            showConnectionPreference();
        }
        @Override public void continuePairing() {
            pairing.openPending(false, 0L);
        }
        @Override public void startPairingScan() {
            pairingScan.start();
        }
        @Override public void switchProfile(String hostId, String pairingRevision) {
            targets.switchProfile(hostId, pairingRevision, "");
        }
        @Override public void removeProfile(String hostId, String pairingRevision) {
            targets.removeProfile(hostId, pairingRevision);
        }
        @Override public void openFleetProblem(OperationsFleetOverview.Problem problem) {
            OperationsActivity.this.openFleetProblem(problem, OperationsDestinationState.CONNECTIONS);
        }
        @Override public void openFleetTimeline() {
            showFleetTimeline(false);
        }
        @Override public void runConnectionSelfCheck() {
            OperationsActivity.this.runConnectionSelfCheck();
        }
        @Override public void refreshFleet() {
            refreshAllOperationsProfiles(OperationsDestinationState.CONNECTIONS);
        }
        @Override public void onConnectionPreferenceChanged() {
            connection.requestDestination(OperationsDestinationState.CONNECTIONS);
            openExistingProfile();
        }
        @Override public void revokeProfile(OperationsProfileRegistry.Profile profile) {
            revokeConnectedProfile(profile);
        }
    }







    private void refreshAllOperationsProfiles(String returnDestination) {
        manualFleetCheck.start(returnDestination);
    }

    private final class ManualFleetCheckHost implements OperationsManualFleetCheckController.Host {
        @Override public void showSweep(int total) {
            setBusy("正在巡检 0 / " + total + " 台电脑…");
            layout.title.setTitle("巡检电脑总览");
            layout.details.setText("只读取每台电脑的脱敏聚合状态；最多并行检查 3 台，使用各自的设备密钥、证书固定和连接偏好。巡检不会切换当前操作目标，也不会执行远程动作。");
        }

        @Override public void showProgress(String returnDestination, int completed, int total) {
            if (returnDestination.equals(navigator.destination())) {
                layout.state.setText(getString(R.string.operations_fleet_progress, completed, total));
            }
        }

        @Override public void clearRemoteSnapshotSecrets(String hostId) {
            clearRemoteWindowSnapshotSecrets(hostId);
        }

        @Override public void onFinished(String returnDestination, OperationsFleetCheckCompletionPolicy.Decision completion) {
            if (completion.activeTargetChanged) {
                resetOperationsClientsForProfileChange();
                OperationsWatchService.restartForProfileChange(OperationsActivity.this);
            }
            if (!returnDestination.equals(navigator.destination())) {
                reconcileVisibleOperationsTarget();
            } else if (!completion.returnsToProblemCenter()) {
                showConnectionPreference();
            } else if (completion.activeTargetChanged) {
                targets.setAttentionFocus("");
                connection.requestDestination(OperationsDestinationState.TRIAGE);
                openExistingProfile();
            } else {
                showProblemCenter();
            }
        }
    }



    private void showPairingSuccessFeedback(boolean existingProfile, String hostId) {
        Snackbar snackbar = Snackbar.make(
                layout.dashboardRefresh,
                PairingSuccessPresentation.message(
                        existingProfile, preferences.getOperationsProfileLabel(hostId)),
                Snackbar.LENGTH_LONG);
        snackbar.setAction(PairingSuccessPresentation.renameAction(),
                v -> promptRenameOperationsProfile(
                        hostId, this::refreshOperationsTargetPresentation));
        snackbar.show();
    }

    private void promptRenameOperationsProfile(String hostId, Runnable afterSave) {
        computerManagement.promptRenameOperationsProfile(hostId, afterSave);
    }

    @Override
    protected void onActivityResult(int requestCode, int resultCode, Intent data) {
        if (settingsPage != null && settingsPage.onActivityResult(requestCode)) {
            return;
        }
        if (pairingScan.onActivityResult(requestCode, resultCode, data)) {
            return;
        }
        super.onActivityResult(requestCode, resultCode, data);
    }

    @Override
    public void onRequestPermissionsResult(
            int requestCode,
            String[] permissions,
            int[] grantResults) {
        if (settingsPage != null && settingsPage.onPermissionResult(requestCode, permissions, grantResults)) {
            return;
        }
        super.onRequestPermissionsResult(requestCode, permissions, grantResults);
    }


    private void resetOperationsClientsForProfileChange() {
        deviceHealth.leavePage();
        capabilityPage.leavePage();
        remoteMonitorPage.leavePage();
        applicationRestart.leavePage();
        connection.resetBinding();
        liveMonitor.leave();
        toolbox.leave();
        navigationView.resetScroll(OperationsDestinationState.TRIAGE);
        leaveProblemCenter();
        remoteActions.leave();
        remoteSnapshotPageGeneration++;
        connectionRequestGeneration++;
        remoteDashboard = false;
        monitorAlertSource.clear();
        problemBadge.reset();
        clearTriageDetailReviewState();
        dashboard.resetBinding();
    }

    private void setCurrentDestination(String destination) {
        deviceHealth.leavePage();
        capabilityPage.leavePage();
        remoteMonitorPage.leavePage();
        applicationRestart.leavePage();
        remoteActions.leave();
        String normalized = OperationsDestinationState.normalize(destination);
        if (!OperationsDestinationState.JOBS.equals(normalized)) {
            directJobs.leavePage();
        }
        if (!OperationsDestinationState.SUPPORT.equals(normalized)) {
            support.leavePage();
        }
        if (!OperationsDestinationState.TOOLS.equals(normalized)) {
            toolbox.leave();
        }
        if (connection.navigate(connectionRecoveryVisible
                && !OperationsDestinationState.OVERVIEW.equals(normalized))) {
            cancelDashboardRefresh();
        }
        if (OperationsDestinationState.PAIRING.equals(navigator.destination())
                && !OperationsDestinationState.PAIRING.equals(normalized)) {
            pairing.leavePage();
        }
        remoteSnapshotPageGeneration++;
        if (OperationsDestinationState.TRIAGE.equals(navigator.destination())
                && !OperationsDestinationState.TRIAGE.equals(normalized)) {
            if (problemCenter.isOpen()) {
                rememberVisibleTopLevelScroll();
            }
            leaveProblemCenter();
        }
        if (!OperationsDestinationState.TRIAGE.equals(normalized)
                && !OperationsDestinationState.TRIAGE.equals(
                        connection.requestedDestination())) {
            targets.setAttentionFocus("");
        }
        if (!OperationsDestinationState.CAPABILITY_DETAIL.equals(normalized)) {
            clearTriageDetailReviewState();
        }
        boolean topLevelTransition = OperationsInPageNavigationPolicy.isTopLevelTransition(
                navigator.destination(), normalized);
        int direction = OperationsInPageNavigationPolicy.motionDirection(
                navigator.destination(),
                normalized,
                navigator.detailParent(),
                navigator.connectionsParent());
        AppScreenMotion.beginContentTransition(
                layout.contentHost,
                direction,
                topLevelTransition);
        navigator.setDestination(normalized);
        boolean settingsVisible = OperationsDestinationState.SETTINGS.equals(normalized);
        layout.dashboardRefresh.setVisibility(settingsVisible ? View.GONE : View.VISIBLE);
        settingsPage.setVisible(settingsVisible);
        refreshDetailsCardVisibility();
        syncTopLevelNavigation();
        refreshOperationsHeaderNavigation();
        restoreTopLevelScroll(normalized);
    }

    private void setDashboardVisible(boolean visible) {
        if (!visible && problemCenter.isOpen()) {
            leaveProblemCenter();
        }
        if (!visible) {
            remoteActions.leave();
        }
        dashboardVisible = visible;
        refreshOperationsHeaderNavigation();
    }

    private void setShowingDashboardSummary(boolean showing) {
        showingDashboardSummary = showing;
        refreshDetailsCardVisibility();
        refreshOperationsHeaderNavigation();
    }

    private void refreshDetailsCardVisibility() {
        if (chrome != null && capabilityPage != null) {
            chrome.updateDetails(navigator.destination(), capabilityPage.path(), showingDashboardSummary, remoteDashboard);
        }
    }

    private void setConnectionRecoveryVisible(boolean visible) {
        connectionRecoveryVisible = visible;
        refreshOperationsHeaderNavigation();
    }

    private void refreshOperationsHeaderNavigation() {
        if (chrome != null && toolbox != null && problemCenter != null && capabilityPage != null) {
            chrome.updateHeader(navigator, dashboardVisible, showingDashboardSummary,
                    connectionRecoveryVisible, remoteDashboard, connection.binding(), capabilityPage.path(),
                    toolbox.hasRefreshClient(), overview.isRefreshing(), capabilityPage.isRefreshing(),
                    problemCenter.isRefreshing(), toolbox.isRefreshing());
        }
    }

    private void refreshOperationsTargetPresentation() {
        refreshOperationsHeaderNavigation();
    }

    private void showTargetedConfirmation(String heading, String body, String negativeLabel, String positiveLabel,
            Runnable confirmedAction) {
        OperationsForegroundConnectionController.Binding target = targets.currentActionTarget();
        if (target == null) {
            return;
        }
        new MaterialAlertDialogBuilder(this)
                .setTitle(heading)
                .setMessage(OperationsTargetPolicy.confirmationMessage(preferences.getOperationsProfileLabel(target.hostId), body))
                .setNegativeButton(negativeLabel, null)
                .setPositiveButton(positiveLabel, (dialog, which) -> targets.runIfCurrent(target, confirmedAction))
                .show();
    }



    private void cancelActionAfterOperationsTargetChange() {
        targets.cancelActionAfterChange();
    }

    private void reconnectAfterOperationsTargetChange() {
        targets.reconnect();
    }

    private boolean enterOverview(boolean relay, JSONObject snapshot) {
        connection.setReady(true);
        scrollDashboardToTop();
        refreshOperationsTargetPresentation();
        leaveSupportCenter();
        leaveLiveMonitor();
        problemBadge.cancelDirectRead(relay);
        remoteDashboard = relay;
        setConnectionRecoveryVisible(false);
        lastRelaySnapshotResponse = snapshot;
        if (restorePendingDestination(!relay)) {
            return false;
        }
        navigator.setDetailParent(OperationsDestinationState.OVERVIEW);
        setCurrentDestination(OperationsDestinationState.OVERVIEW);
        setDashboardVisible(true);
        setShowingDashboardSummary(true);
        return true;
    }

    private void showOperationsToolboxPage() {
        scrollDashboardToTop();
        refreshOperationsTargetPresentation();
        leaveSupportCenter();
        leaveLiveMonitor();
        navigator.setDetailParent(OperationsDestinationState.OVERVIEW);
        setConnectionRecoveryVisible(false);
        setCurrentDestination(OperationsDestinationState.TOOLS);
        setDashboardVisible(true);
        setShowingDashboardSummary(false);
        OperationsToolboxView page = new OperationsToolboxView(this, themeManager, dashboardUi,
                layout.title, layout.state, layout.details, layout.progress, layout.dashboardScroll, layout.actions);
        toolbox.open(page, connection.binding(), remoteDashboard, lastRelaySnapshotResponse);
        if (!remoteDashboard) {
            scheduleConnectionHeartbeat();
        }
    }

    private void clearTriageDetailReviewState() {
        triageDetailReview.clear();
    }

    private OperationsToolboxController createToolboxController() {
        OperationsToolboxController controller = new OperationsToolboxController(
                preferences, new OperationsToolboxController.Host() {
                    @Override
                    public OperationsForegroundConnectionController.Binding currentBinding() {
                        return connection.binding();
                    }

                    @Override
                    public boolean hasRecentRemoteTask() {
                        return remoteActions.hasRecentRequest();
                    }

                    @Override
                    public void prepareToolNavigation() {
                        navigator.setDetailParent(OperationsDestinationState.TOOLS);
                    }

                    @Override
                    public void refreshChanged() {
                        refreshOperationsHeaderNavigation();
                    }

                    @Override
                    public void targetChanged() {
                        reconnectFromToolPage();
                    }

                    @Override
                    public void relayFreshnessChanged(boolean fresh) {
                        dashboard.setRemoteFresh(fresh);
                    }

                    @Override
                    public void verifiedRelaySnapshot(JSONObject snapshot, boolean fresh) {
                        lastRelaySnapshotResponse = snapshot;
                        updateProblemNavigationFromMonitor(
                                OperationsRemoteMonitorPresentation.monitor(snapshot), true, fresh);
                    }
                });
        controller.directAction(ACTION_CONNECTION_CHECK, this::runConnectionSelfCheck);
        controller.directAction(ACTION_LIVE_MONITOR, this::showLiveMonitor);
        controller.directAction(ACTION_DEVICE_HEALTH, this::showDeviceHealthOverview);
        controller.directAction(ACTION_SERVICES_HEALTH, () -> showDashboardCapabilityDetails(PATH_SERVICE_HEALTH));
        controller.directAction(ACTION_SHOW_WINDOW, () -> workstation.showWindow());
        controller.directAction(ACTION_MINIMIZE_WINDOW, () -> workstation.confirmMinimizeWindow());
        controller.directAction(ACTION_CANCEL_FLOW, () -> workstation.checkAndConfirmFlowCancellation());
        controller.directAction(ACTION_RECOVER_MESSAGE, () -> maintenance.confirmMessageRecovery());
        controller.directAction(ACTION_RESTART_MQTT, () -> maintenance.confirmMqttRestart());
        controller.directAction(ACTION_RECENT_EVENTS, () -> showDashboardCapabilityDetails(PATH_RECENT_EVENTS));
        controller.directAction(ACTION_FAILURES, () -> showDashboardCapabilityDetails(PATH_FAILURE_EVIDENCE));
        controller.directAction(ACTION_JOBS, this::showJobs);
        controller.directAction(ACTION_AUDIT, () -> showDashboardCapabilityDetails(PATH_AUDIT));
        controller.directAction(ACTION_CREATE_DIAGNOSTIC, this::confirmCreateDiagnosticJob);
        controller.directAction(ACTION_CREATE_SNAPSHOT, this::confirmCreateWindowSnapshotJob);
        controller.directAction(ACTION_SHARE_SUMMARY, () -> evidenceActions.readAndShareSummary());
        controller.directAction(ACTION_SUPPORT, this::showSupportCenter);
        controller.directAction(ACTION_DEPLOYMENT, () -> maintenance.confirmDeploymentReceipt());
        controller.relayAction(ACTION_SHOW_WINDOW,
                () -> remoteActions.submit(OperationsRelayPolicy.CAPABILITY_SHOW_WINDOW, new JSONObject()));
        controller.relayAction(ACTION_MINIMIZE_WINDOW, () -> remoteActions.confirmMinimizeWindow());
        controller.relayAction(ACTION_CANCEL_FLOW,
                () -> workstation.confirmFlowCancellation(remoteActions.allows(
                        OperationsRelayPolicy.CAPABILITY_CANCEL_FLOW)));
        controller.relayAction(ACTION_RECOVER_MESSAGE, () -> remoteActions.confirmMessageRecovery());
        controller.relayAction(ACTION_RESTART_MQTT, () -> remoteActions.confirmMqttRestart());
        controller.relayAction(ACTION_CREATE_DIAGNOSTIC, () -> remoteActions.confirmDiagnostics());
        controller.relayAction(ACTION_FAILURES, () -> remoteActions.readFailureEvidence());
        controller.relayAction(ACTION_CREATE_SNAPSHOT, () -> remoteActions.confirmWindowSnapshot());
        controller.commonAction(ACTION_RESTART_APPLICATION, () -> maintenance.confirmApplicationRestart());
        controller.commonAction(ACTION_RECENT_REMOTE_TASK, () -> remoteActions.openRecentRequest());
        controller.commonAction(ACTION_TIMELINE, this::showOperationsWatchHistory);
        return controller;
    }

    private void showLatestRemoteMonitorDetail(String section) {
        remoteMonitorPage.open(section, OperationsRemoteMonitorPresentation.forHost(
                lastRelaySnapshotResponse, preferences.getOperationsHostId()));
    }

    private final class RemoteMonitorHost implements OperationsRemoteMonitorPage.Host {
        @Override
        public void enter() {
            setCurrentDestination(OperationsDestinationState.CAPABILITY_DETAIL);
            setShowingDashboardSummary(false);
        }

        @Override public OperationsForegroundConnectionController.Binding binding() { return connection.binding(); }
        @Override public String backLabel() { return operationsDetailBackLabel(); }
        @Override public void back() { returnFromOperationsDetail(); }
        @Override public void cacheSnapshot(JSONObject snapshot) { lastRelaySnapshotResponse = snapshot; }
        @Override public void showError(Exception failure) { showTransientError(failure); }
        @Override public void scheduleHeartbeat() { scheduleConnectionHeartbeat(); }

        @Override
        public boolean owns(OperationsForegroundConnectionController.Binding binding) {
            return binding == connection.binding() && remoteDashboard && dashboardVisible
                    && OperationsDestinationState.CAPABILITY_DETAIL.equals(navigator.destination())
                    && !isFinishing() && !isDestroyed();
        }
    }

    private OperationsActionOrigin currentActionOrigin() {
        return new OperationsActionOrigin(connection.binding(), remoteSnapshotPageGeneration,
                navigator.destination(), capabilityPage.path(), remoteDashboard);
    }

    private final class RemoteActionsNavigation implements OperationsRemoteActions.Navigation {
        @Override
        public OperationsActionOrigin origin() {
            return currentActionOrigin();
        }

        @Override
        public JSONObject verifiedSnapshot() {
            return lastRelaySnapshotResponse;
        }

        @Override
        public boolean isForeground() {
            return activityResumed;
        }

        @Override
        public void confirm(String heading, String body, String accept, Runnable confirmed) {
            showTargetedConfirmation(heading, body, "取消", accept, confirmed);
        }

        @Override
        public void enterReceipt(boolean recentlyOpened) {
            if (recentlyOpened) {
                navigator.setDetailParent(OperationsDestinationState.TOOLS);
            }
            setCurrentDestination(OperationsDestinationState.CAPABILITY_DETAIL);
            setShowingDashboardSummary(false);
            leaveSupportCenter();
            leaveLiveMonitor();
            scrollDashboardToTop();
            setDashboardVisible(true);
        }

        @Override
        public String backLabel() {
            return operationsDetailBackLabel();
        }

        @Override
        public void back() {
            returnFromOperationsDetail();
        }

        @Override
        public void clearFlowCancelAvailability() {
            dashboard.setFlowCanCancel(false);
        }

        @Override
        public void targetChanged() {
            cancelActionAfterOperationsTargetChange();
        }

        @Override
        public void reconcileTarget() {
            reconcileVisibleOperationsTarget();
        }
    }

    private void clearRemoteWindowSnapshotSecrets(String hostId) {
        evidenceStore.clearRemoteSnapshotSecrets(hostId);
    }

    private void showCurrentDashboard() {
        scrollDashboardToTop();
        if (!connection.isReady() || !preferences.isActiveOperationsPairing(
                connection.hostId(), connection.pairingRevision())) {
            openExistingProfile();
            return;
        }
        if (remoteDashboard && lastRelaySnapshotResponse != null) {
            overview.openRelay(lastRelaySnapshotResponse);
        } else {
            overview.openDirect(null, null);
        }
    }

    private boolean restorePendingDestination(boolean directConnectionAvailable) {
        return navigator.restorePending(directConnectionAvailable);
    }

    private boolean openPendingOperationsDestination() {
        return navigator.openRequested(remoteDashboard);
    }

    private void showOperationsWatchHistory() {
        enterComputerManagementPage(OperationsDestinationState.HISTORY, "运维时间线", false);
        watchHistory.showHistory();
    }

    private final class WatchHistoryHost implements OperationsWatchHistoryView.Host {
        @Override public void reopenHistory() {
            showOperationsWatchHistory();
        }
        @Override public void openFleet(boolean issuesOnly) {
            showFleetTimeline(issuesOnly);
        }
        @Override public void openConnections() {
            showConnectionPreference();
        }
        @Override public String backLabel() {
            return operationsDetailBackLabel();
        }
        @Override public void goBack() {
            returnFromOperationsDetail();
        }
        @Override public void shareText(String subject, String report) {
            shareSafeText(subject, report);
        }
    }

    private void showFleetTimeline(boolean issuesOnly) {
        enterComputerManagementPage(issuesOnly ? OperationsDestinationState.FLEET_ISSUES
                : OperationsDestinationState.FLEET_ALL, "全部电脑动态", false);
        watchHistory.showFleet(issuesOnly);
    }



    private void ensureOperationsWatchRunning() {
        OperationsWatchService.start(this);
    }

    private void cancelDashboardRefresh() {
        if (overview != null) {
            overview.cancelRefresh();
        }
    }

    private final class OverviewHost implements OperationsOverviewSession.Host {
        @Override public boolean enter(boolean relay, JSONObject snapshot) { return enterOverview(relay, snapshot); }
        @Override public boolean resumed() { return activityResumed; }
        @Override public boolean pageVisible() { return dashboardVisible; }
        @Override public boolean summaryVisible() { return showingDashboardSummary; }
        @Override public boolean usingRelay() { return remoteDashboard; }
        @Override public boolean openPending() { return openPendingOperationsDestination(); }
        @Override public JSONObject cachedRelay() { return lastRelaySnapshotResponse; }
        @Override public void cacheRelay(JSONObject snapshot) { lastRelaySnapshotResponse = snapshot; }
        @Override public void refreshHeader() { refreshOperationsHeaderNavigation(); }
        @Override public void readApplication() { loadDashboardSnapshot(); }
        @Override public void ensureWatch() { ensureOperationsWatchRunning(); }
        @Override public void scheduleHeartbeat() { scheduleConnectionHeartbeat(); }
        @Override public void runHeartbeat() { runConnectionHeartbeat(); }
    }

    private void scheduleConnectionHeartbeat() {
        connection.scheduleHeartbeat(OperationsConnectionRecoveryPolicy.shouldSchedule(
                activityResumed,
                dashboardVisible,
                showingDashboardSummary,
                connectionRecoveryVisible,
                preferences.hasOperationsProfile()));
    }

    @Override
    protected void onNewIntent(Intent intent) {
        super.onNewIntent(intent);
        setIntent(intent);
        OperationsTargetCoordinator.IntentRequest request = targets.accept(intent);
        targets.prepareRuntimeRequest(request);
        String rawPairing = OperationsPairingScan.consumeLaunchPayload(intent);
        if (rawPairing != null && !rawPairing.isEmpty()) {
            pairing.begin(rawPairing);
        } else {
            targets.openRuntimeRequest(request);
        }
    }


    private void runConnectionHeartbeat() {
        if (!OperationsConnectionRecoveryPolicy.shouldStart(
                activityResumed,
                dashboardVisible,
                showingDashboardSummary,
                connectionRecoveryVisible,
                preferences.hasOperationsProfile(),
                connection.hasForegroundAttempt())) {
            return;
        }
        if (connectionRecoveryVisible) {
            layout.state.setText(OperationsRecoveryOverview.checkingStatus());
        }
        connection.open(false, connectionRecoveryVisible);
    }

    private void revokeConnectedProfile(OperationsProfileRegistry.Profile target) {
        targets.revoke(target);
    }

    private void showKnownRevokedProfile(String hostId) {
        targets.showRevoked(hostId);
    }

    private String directConnectionState() {
        return OperationsDashboardOverview.directConnectionState(
                OperationsConnectionPreference.prefersRelay(
                        preferences.getOperationsConnectionPreference()))
                + "\n" + monitoringSummary();
    }

    private String remoteConnectionState(boolean hostFresh) {
        return OperationsDashboardOverview.remoteConnectionState(
                hostFresh,
                OperationsConnectionPreference.prefersRelay(
                        preferences.getOperationsConnectionPreference()))
                + "\n" + monitoringSummary();
    }

    private String monitoringSummary() {
        return OperationsDashboardOverview.monitoringSummary(
                preferences.isOperationsWatchUserEnabled(), attentionRemindersAvailable());
    }

    private boolean attentionRemindersAvailable() {
        return NotificationPermissionPolicy.canPostAttention(
                Build.VERSION.SDK_INT,
                NotificationPermissionState.hasRuntimePermission(this),
                NotificationPermissionState.appNotificationsEnabled(this),
                NotificationPermissionState.attentionChannelEnabled(this));
    }

    private Button dashboardButton(String label, View.OnClickListener listener) {
        return dashboardUi.dashboardButton(label, listener);
    }

    private Button dashboardPrimaryButton(String label, View.OnClickListener listener) {
        return dashboardUi.dashboardPrimaryButton(label, listener);
    }

    private OperationsSurfaceRoutes createSurfaceRoutes() {
        Map<OperationsSurfaceRoutes.Route, Runnable> routes = new EnumMap<>(OperationsSurfaceRoutes.Route.class);
        routes.put(OperationsSurfaceRoutes.Route.CONNECTION_CHECK, this::runConnectionSelfCheck);
        routes.put(OperationsSurfaceRoutes.Route.DEVICE_HEALTH, this::showDeviceHealthOverview);
        routes.put(OperationsSurfaceRoutes.Route.LIVE_MONITOR, this::showLiveMonitor);
        routes.put(OperationsSurfaceRoutes.Route.PROBLEMS, this::showProblemCenter);
        routes.put(OperationsSurfaceRoutes.Route.NOTIFICATION_SETTINGS, () -> openMainTab(MainActivity.TAB_SETTINGS));
        routes.put(OperationsSurfaceRoutes.Route.JOBS, this::showJobs);
        routes.put(OperationsSurfaceRoutes.Route.SHOW_WINDOW, () -> workstation.showWindow());
        routes.put(OperationsSurfaceRoutes.Route.CONFIRM_MQTT_RESTART, () -> maintenance.confirmMqttRestart());
        routes.put(OperationsSurfaceRoutes.Route.CONFIRM_MESSAGE_RECOVERY, () -> maintenance.confirmMessageRecovery());
        return new OperationsSurfaceRoutes(routes, this::showDashboardCapabilityDetails,
                this::showLatestRemoteMonitorDetail,
                () -> navigator.setDetailParent(OperationsDestinationState.TRIAGE),
                finding -> triageDetailReview.prepare(finding, connection.binding()));
    }

    private final class DashboardHost implements OperationsDashboardController.Host {
        @Override
        public OperationsForegroundConnectionController.Binding binding() {
            return connection.binding();
        }

        @Override
        public boolean isVisible(boolean relay) {
            return relay == remoteDashboard && dashboardVisible && showingDashboardSummary
                    && OperationsDestinationState.OVERVIEW.equals(navigator.destination())
                    && !isFinishing() && !isDestroyed();
        }

        @Override
        public String connectionLabel(boolean relay, boolean fresh) {
            return relay ? remoteConnectionState(fresh) : directConnectionState();
        }

        @Override
        public boolean remindersAvailable() {
            return attentionRemindersAvailable();
        }

        @Override
        public void openStatusRow(OperationsDashboardStatusFormatter.Row row) {
            surfaceRoutes.dashboardRow(row, remoteDashboard);
        }

        @Override
        public void openPriority(String action) {
            surfaceRoutes.dashboardPriority(action, remoteDashboard);
        }

        @Override
        public void onMonitor(JSONObject monitor, boolean relay, boolean fresh) {
            updateProblemNavigationFromMonitor(monitor, relay, fresh);
        }
    }

    private void scrollDashboardToTop() {
        navigationView.scrollDashboardToTop();
    }

    private void restoreTopLevelScroll(String destination) {
        navigationView.restoreScroll(destination);
    }



    private void rememberVisibleTopLevelScroll() {
        navigationView.rememberVisibleScroll();
    }

    private void addDashboardTaskGroup(
            String heading, String supportingText, Button primaryAction, Button secondaryAction) {
        dashboardUi.addDashboardTaskGroup(heading, supportingText, primaryAction, secondaryAction);
    }




    private void showExistingProfileFailure(Exception localException, Exception relayException) {
        scrollDashboardToTop();
        leaveSupportCenter();
        leaveLiveMonitor();
        problemBadge.cancelDirectRead(true);
        connection.setReady(false);
        lastRelaySnapshotResponse = null;
        remoteDashboard = false;
        if ((OperationsDestinationState.SETTINGS.equals(connection.restoredDestination())
                || OperationsDestinationState.isConnectionRecoveryDestination(connection.restoredDestination()))
                && restorePendingDestination(false)) {
            return;
        }
        if (openPendingConnectionRecoveryDestination()) {
            return;
        }
        setCurrentDestination(OperationsDestinationState.OVERVIEW);
        setDashboardVisible(true);
        setShowingDashboardSummary(false);
        setConnectionRecoveryVisible(true);
        connectionView.showRecovery(localException, relayException);
        scheduleConnectionHeartbeat();
    }

    private boolean openPendingConnectionRecoveryDestination() {
        return navigator.openRequestedRecovery();
    }

    private void runConnectionSelfCheck() {
        setCurrentDestination(OperationsDestinationState.CONNECTION_CHECK);
        setShowingDashboardSummary(false);
        setConnectionRecoveryVisible(false);
        scrollDashboardToTop();
        refreshOperationsTargetPresentation();
        leaveSupportCenter();
        leaveLiveMonitor();
        setDashboardVisible(true);
        connectionView.check(connection);
    }

    private final class ConnectionRoutes implements OperationsConnectionView.Routes {
        @Override public void reconnect() { openExistingProfile(); }
        @Override public void selfCheck() { runConnectionSelfCheck(); }
        @Override public void connections() { showConnectionPreference(); }
        @Override public void back() { navigateUpWithinOperations(); }

        @Override
        public String backLabel() {
            String label = OperationsInPageNavigationPolicy.navigateUpLabel(
                    OperationsDestinationState.CONNECTION_CHECK, navigator.detailParent(), false, false);
            return label.isEmpty() ? "返回连接方式" : label;
        }
    }


    private void confirmRemoveOperationsProfile(String hostId, String label) {
        computerManagement.confirmRemoveOperationsProfile(hostId, label);
    }

    private void showProblemCenter() {
        OperationsForegroundConnectionController.Binding binding = connection.binding();
        if (binding == null || !preferences.isActiveOperationsPairing(binding.hostId, binding.revision)) {
            connection.requestDestination(OperationsDestinationState.TRIAGE);
            openExistingProfile();
            return;
        }
        if (OperationsDestinationState.TRIAGE.equals(navigator.destination())
                && problemCenter.isOpenFor(binding, remoteDashboard)) {
            problemCenter.refresh();
            return;
        }
        cancelDashboardRefresh();
        navigator.setDetailParent(OperationsDestinationState.OVERVIEW);
        setCurrentDestination(OperationsDestinationState.TRIAGE);
        setShowingDashboardSummary(false);
        setConnectionRecoveryVisible(false);
        leaveSupportCenter();
        leaveLiveMonitor();
        setDashboardVisible(true);
        layout.progress.setVisibility(View.GONE);
        layout.title.setTitle("问题中心");
        problemCenter.open(binding, remoteDashboard,
                remoteDashboard ? OperationsRemoteMonitorPresentation.forHost(
                        lastRelaySnapshotResponse, binding.hostId) : null);
    }

    private boolean refreshProblemCenter() {
        return problemCenter.refresh();
    }

    private void leaveProblemCenter() {
        problemCenter.leave();
    }

    private final class ProblemCenterHost implements OperationsProblemCenterController.Host {
        @Override
        public boolean isVisible(boolean relay) {
            return dashboardVisible && OperationsDestinationState.TRIAGE.equals(navigator.destination())
                    && relay == remoteDashboard;
        }

        @Override
        public boolean isFleetCheckInFlight() {
            return manualFleetCheck.isRunning();
        }

        @Override
        public String attentionFocus() {
            return targets.attentionFocus();
        }

        @Override
        public void onRefreshStateChanged() {
            refreshOperationsHeaderNavigation();
        }

        @Override
        public void onRelayEvidence(JSONObject report) {
            lastRelaySnapshotResponse = report;
        }

        @Override
        public void onRelayFreshness(boolean fresh) {
            dashboard.setRemoteFresh(fresh);
        }

        @Override
        public void openSelfCheck() {
            runConnectionSelfCheckFromTriage();
        }

        @Override
        public void refreshFleet() {
            refreshAllOperationsProfiles(OperationsDestinationState.TRIAGE);
        }

        @Override
        public void openFleetProblem(OperationsFleetOverview.Problem problem) {
            OperationsActivity.this.openFleetProblem(problem, OperationsDestinationState.TRIAGE);
        }

        @Override
        public void confirmRemoveProfile(OperationsFleetOverview.Problem problem) {
            confirmRemoveOperationsProfile(problem.hostId, problem.profileLabel);
        }

        @Override
        public void openDirectAction(String actionId, OperationsTriagePresentation.Finding finding) {
            surfaceRoutes.directTriage(actionId, finding);
        }

        @Override
        public void openRelayDetail(String section, JSONObject report) {
            navigator.setDetailParent(OperationsDestinationState.TRIAGE);
            remoteMonitorPage.open(section, report);
        }

        @Override
        public void openLiveMonitor(int recoveryCount) {
            if (recoveryCount > 0) {
                showDeviceRecoveryMonitor(recoveryCount);
            } else {
                showLiveMonitorFromTriage();
            }
        }
    }

    private void reconcileVisibleOperationsTarget() {
        targets.reconcile();
    }

    private final class TargetHost implements OperationsTargetCoordinator.Host {
        @Override public boolean isRelay() {
            return remoteDashboard;
        }

        @Override public boolean isConnectionVisible() {
            return showingDashboardSummary || connectionRecoveryVisible;
        }

        @Override public boolean hasChangedDeviceHealthTarget() {
            return deviceHealth.hasChangedTarget();
        }

        @Override public String changedFeatureDestination() {
            if (remoteActions.hasChangedTarget() || support.hasChangedTarget() || directJobs.hasChangedTarget()
                    || liveMonitor.hasChangedTarget() || toolbox.hasChangedTarget()) {
                return OperationsDestinationState.TOOLS;
            }
            return problemCenter.hasChangedTarget() || triageDetailReview.hasChangedTarget()
                    ? OperationsDestinationState.TRIAGE : "";
        }

        @Override public void resetBinding() {
            resetOperationsClientsForProfileChange();
            refreshOperationsTargetPresentation();
        }

        @Override public void openConnection() {
            openExistingProfile();
        }

        @Override public void openSettings() {
            showSettingsPage();
        }

        @Override public void openPendingPairing(boolean restoring, long deadline) {
            pairing.openPending(restoring, deadline);
        }

        @Override public void onAttentionFocusChanged() {
            problemCenter.focusChanged();
        }

        @Override public void showRevoked(Runnable remove) {
            connectionRequestGeneration++;
            problemBadge.cancelDirectRead(true);
            connection.setReady(false);
            refreshOperationsTargetPresentation();
            showError("配对授权已失效", "这台电脑已撤销设备授权，其他已配对电脑仍可使用。", remove);
        }

        @Override public void showUnpaired() {
            showError("尚未安全配对", "请返回并扫描电脑端的现场运维配对码。", null);
        }

        @Override public void onProfileRemoved() {
            leaveSupportCenter();
            leaveLiveMonitor();
            resetOperationsClientsForProfileChange();
            setDashboardVisible(false);
        }

        @Override public void clearSnapshotSecrets(String hostId) {
            clearRemoteWindowSnapshotSecrets(hostId);
        }
    }

    private void openFleetProblem(OperationsFleetOverview.Problem problem, String parentDestination) {
        targets.openFleetProblem(problem, parentDestination);
    }

    private void showLiveMonitorFromTriage() {
        navigator.setDetailParent(OperationsDestinationState.TRIAGE);
        showLiveMonitor();
    }

    private void runConnectionSelfCheckFromTriage() {
        navigator.setDetailParent(OperationsDestinationState.TRIAGE);
        runConnectionSelfCheck();
    }

    private void addTriageDetailReviewAction() {
        triageDetailReview.addAction();
    }

    private void refreshTriageDetailReviewAction() {
        triageDetailReview.refreshAction();
    }

    private final class TriageDetailReviewHost implements OperationsTriageDetailReviewController.Host {
        @Override
        public boolean isDashboardVisible() {
            return dashboardVisible;
        }

        @Override
        public String destination() {
            return navigator.destination();
        }

        @Override
        public String detailPath() {
            return capabilityPage.path();
        }

        @Override
        public boolean canRestartMqtt() {
            var model = capabilityDetails.serviceHealth();
            return model != null && model.canRestartMqtt;
        }

        @Override
        public boolean isMqttRestarting() {
            return maintenance.isRestartingMqtt();
        }

        @Override
        public boolean isDetailRefreshing() {
            return capabilityPage.isRefreshing();
        }

        @Override
        public boolean isRecoveringMessages() {
            return maintenance.isRecoveringMessages();
        }

        @Override
        public OperationsRecentEventsRefreshPresentation.Snapshot recentEventsSnapshot() {
            return capabilityDetails.recentEvents();
        }

        @Override
        public void confirmRestartMqtt() {
            maintenance.confirmMqttRestart();
        }

        @Override
        public void refreshDeviceHealth() {
            showDeviceHealthOverview();
        }

        @Override
        public void refreshDashboardDetail() {
            capabilityPage.refreshDetail();
        }

    }

    private void showJobs() {
        setCurrentDestination(OperationsDestinationState.JOBS);
        setShowingDashboardSummary(false);
        setDashboardVisible(true);
        leaveSupportCenter();
        leaveLiveMonitor();
        directJobs.open(connection.hostId(), connection.pairingRevision(), connection.direct());
    }

    private final class LocalPageActions implements OperationsLocalPageActions {
        @Override public String backLabel() { return operationsDetailBackLabel(); }
        @Override public void back() { returnFromOperationsDetail(); }
        @Override public void showError(Exception failure) { showTransientError(failure); }
        @Override
        public void confirm(String heading, String body, String cancel, String accept, Runnable confirmed) {
            showTargetedConfirmation(heading, body, cancel, accept, confirmed);
        }
    }

    private void confirmCreateDiagnosticJob() {
        evidenceActions.confirmCreateDiagnostic();
    }

    private void confirmCreateWindowSnapshotJob() {
        evidenceActions.confirmCreateSnapshot();
    }

    private final class EvidenceHost implements OperationsEvidenceActions.Host {
        @Override
        public OperationsForegroundConnectionController.Binding binding() {
            return connection.binding();
        }

        @Override
        public int pageGeneration() {
            return remoteSnapshotPageGeneration;
        }

        @Override
        public boolean owns(OperationsForegroundConnectionController.Binding binding, int pageGeneration) {
            return binding == connection.binding() && pageGeneration == remoteSnapshotPageGeneration
                    && !isFinishing() && !isDestroyed();
        }

        @Override
        public void confirm(String heading, String body, String cancel, String accept, Runnable confirmed) {
            showTargetedConfirmation(heading, body, cancel, accept, confirmed);
        }

        @Override
        public void showError(Exception failure) {
            showTransientError(failure);
        }

        @Override
        public void openJobs() {
            showJobs();
        }
    }

    private final class ActionHost implements
            OperationsMaintenanceController.Host, OperationsWorkstationController.Host {
        @Override
        public OperationsActionOrigin origin() {
            return currentActionOrigin();
        }

        @Override
        public void confirm(String heading, String body, String cancel, String accept, Runnable confirmed) {
            showTargetedConfirmation(heading, body, cancel, accept, confirmed);
        }

        @Override
        public void targetChanged() {
            cancelActionAfterOperationsTargetChange();
        }

        @Override
        public void prepareWindowAction() {
            setShowingDashboardSummary(false);
        }

        @Override
        public boolean isShowingDashboardSummary() {
            return showingDashboardSummary;
        }

        @Override
        public void setDashboardCanCancel(boolean available) {
            dashboard.setFlowCanCancel(available);
        }

        @Override
        public void availabilityChanged(boolean messages) {
            refreshTriageDetailReviewAction();
            if (messages) {
                capabilityPage.renderMessageChannel();
            }
        }

        @Override
        public void refreshDetail(String path) {
            capabilityPage.read(path, false);
        }

        @Override
        public void refreshProblems() {
            refreshProblemCenter();
        }

        @Override
        public void showTools() {
            showOperationsToolboxPage();
        }

        @Override
        public void showJobs() {
            OperationsActivity.this.showJobs();
        }

        @Override
        public void showOverview() {
            showCurrentDashboard();
        }

        @Override
        public void showRestartFailure() {
            setDashboardVisible(false);
        }

        @Override
        public void reconnect() {
            openExistingProfile();
        }

        @Override
        public void runConnectionCheck() {
            runConnectionSelfCheck();
        }

        @Override
        public void showError(Exception failure) {
            showTransientError(failure);
        }

        @Override
        public void submitRelayTask(String capabilityId) {
            remoteActions.submit(capabilityId, new JSONObject());
        }
    }

    private void showSupportCenter() {
        setCurrentDestination(OperationsDestinationState.SUPPORT);
        setShowingDashboardSummary(false);
        leaveLiveMonitor();
        support.open(connection.hostId(), connection.pairingRevision(), connection.direct());
    }

    private void leaveSupportCenter() {
        support.leavePage();
    }

    private void showLiveMonitor() {
        openLiveMonitor(0);
    }

    private void openLiveMonitor(int deviceAttentionBaseline) {
        OperationsForegroundConnectionController.Binding binding = connection.binding();
        if (binding == null) {
            reconnectFromToolPage();
            return;
        }
        setCurrentDestination(OperationsDestinationState.LIVE_MONITOR);
        setShowingDashboardSummary(false);
        leaveSupportCenter();
        setDashboardVisible(true);
        OperationsLiveMonitorView page = new OperationsLiveMonitorView(
                this, themeManager, dashboardUi, layout.title, layout.progress, layout.state, layout.details,
                operationsDetailBackLabel(), this::confirmCancelCurrentFlow,
                this::returnFromOperationsDetail);
        liveMonitor.open(page, binding.direct, binding.hostId, binding.revision,
                deviceAttentionBaseline);
    }

    private void leaveLiveMonitor() {
        liveMonitor.leave();
    }

    private void reconnectFromToolPage() {
        if (connection.requestedDestination().isEmpty()) {
            connection.requestDestination(OperationsDestinationState.TOOLS);
        }
        reconnectAfterOperationsTargetChange();
    }

    private void confirmCancelCurrentFlow() {
        boolean available = liveMonitor.isVisible()
                ? liveMonitor.canCancel()
                : showingDashboardSummary && dashboard.flowCanCancel();
        workstation.confirmFlowCancellation(available);
    }

    private void showTransientError(Exception ex) {
        chrome.showReadFailure(ex);
    }

    private void loadDashboardSnapshot() {
        capabilityPage.read(PATH_APPLICATION, true);
    }

    private void showDashboardCapabilityDetails(String path) {
        clearTriageDetailReviewState();
        setCurrentDestination(OperationsDestinationState.CAPABILITY_DETAIL);
        setDashboardVisible(true);
        capabilityPage.open(path);
    }

    private final class CapabilityHost implements OperationsCapabilityPage.Host {
        @Override public int pageGeneration() { return remoteSnapshotPageGeneration; }
        @Override public OperationsForegroundConnectionController.Binding binding() { return connection.binding(); }
        @Override public String directConnectionState() { return OperationsActivity.this.directConnectionState(); }
        @Override public void refreshHeader() { refreshOperationsHeaderNavigation(); }
        @Override public void addReviewAction() { addTriageDetailReviewAction(); }
        @Override public void refreshReviewAction() { refreshTriageDetailReviewAction(); }
        @Override public void openPerformanceMonitor() { showPerformanceLiveMonitor(); }
        @Override public void openRecentEventAction(String action) { surfaceRoutes.recentEvent(action); }

        @Override
        public boolean ownsPage(int generation) {
            return generation == remoteSnapshotPageGeneration && !isFinishing() && !isDestroyed();
        }

        @Override
        public void prepareRead(boolean dashboardSnapshot) {
            setShowingDashboardSummary(dashboardSnapshot);
            leaveSupportCenter();
            leaveLiveMonitor();
        }

        @Override
        public void refreshLayout() {
            refreshDetailsCardVisibility();
            refreshOperationsHeaderNavigation();
        }
    }

    private void showPerformanceLiveMonitor() {
        navigator.setDetailParent(OperationsDestinationState.TRIAGE);
        showLiveMonitor();
    }

    private void showDeviceHealthOverview() {
        deviceHealth.open(!OperationsDestinationState.isTriage(navigator.destination()));
    }

    private final class DeviceHealthHost implements OperationsDeviceHealthController.Host {
        @Override public OperationsForegroundConnectionController.Binding binding() {
            return connection.binding();
        }

        @Override public boolean isPageVisible() {
            return dashboardVisible;
        }

        @Override public void preparePage() {
            setShowingDashboardSummary(false);
            leaveSupportCenter();
            leaveLiveMonitor();
        }

        @Override public void showFailure(Exception failure) {
            showTransientError(failure);
        }

        @Override public void openProblems() {
            showProblemCenter();
        }

        @Override public void openRecoveryMonitor(int attentionCount) {
            showDeviceRecoveryMonitor(attentionCount);
        }
    }

    private void showDeviceRecoveryMonitor(int attentionCount) {
        String parentCandidate = OperationsDestinationState.CAPABILITY_DETAIL.equals(
                OperationsDestinationState.normalize(navigator.destination()))
                ? navigator.detailParent() : navigator.destination();
        navigator.setDetailParent(OperationsInPageNavigationPolicy.normalizeDetailParent(
                parentCandidate));
        openLiveMonitor(attentionCount);
    }

    private void shareSafeText(String subject, String report) {
        evidenceView.shareText(subject, report);
    }


    private void setBusy(String message) {
        prepareConnectionMessage();
        chrome.showBusy(message);
    }

    private void showError(String heading, String message, Runnable recovery) {
        prepareConnectionMessage();
        chrome.showProfileFailure(heading, message, recovery);
    }

    private void prepareConnectionMessage() {
        cancelDashboardRefresh();
        setConnectionRecoveryVisible(false);
        pairing.leavePage();
        leaveSupportCenter();
        leaveLiveMonitor();
        setDashboardVisible(false);
    }

    @Override
    protected void onPause() {
        activityResumed = false;
        connection.onPause();
        cancelDashboardRefresh();
        pairing.onPause();
        support.onPause();
        liveMonitor.onPause();
        super.onPause();
    }

    @Override
    protected void onRestart() {
        super.onRestart();
        syncTopLevelNavigation();
    }

    private void syncTopLevelNavigation() {
        navigationView.sync();
    }

    @Override
    protected void onSaveInstanceState(Bundle outState) {
        navigator.saveState(outState);
        navigationView.saveState(outState);
        outState.putString(STATE_REQUESTED_DESTINATION, connection.destinationForSave());
        outState.putString(STATE_ATTENTION_FOCUS, targets.attentionFocus());
        outState.putLong(STATE_PAIRING_CHECK_DEADLINE, pairing.deadline());
        super.onSaveInstanceState(outState);
    }

    @Override
    protected void onStart() {
        super.onStart();
        remoteActions.onStart();
        targets.startObserving();
    }

    @Override
    protected void onStop() {
        targets.stopObserving();
        remoteActions.onStop();
        super.onStop();
    }

    @Override
    protected void onResume() {
        super.onResume();
        settingsPage.onResume();
        pairingScan.onResume();
        syncTopLevelNavigation();
        problemBadge.refresh();
        activityResumed = true;
        refreshOperationsTargetPresentation();
        if (preferences != null && preferences.hasOperationsProfile()) {
            OperationsWatchService.start(this);
        }
        if (connection.shouldReopenOnResume()) {
            openExistingProfile();
        } else if (connection.isReady() && showingDashboardSummary) {
            dashboard.showChannelState(remoteDashboard);
        }
        support.onResume();
        liveMonitor.onResume();
        pairing.onResume();
        remoteActions.onResume();
        scheduleConnectionHeartbeat();
    }

    @Override
    protected void onDestroy() {
        capabilityPage.leavePage();
        remoteMonitorPage.leavePage();
        maintenance.close();
        workstation.close();
        toolbox.close();
        applicationRestart.close();
        connection.close();
        problemBadge.close();
        connectionRequestGeneration++;
        manualFleetCheck.close();
        pairing.close();
        problemCenter.close();
        deviceHealth.leavePage();
        triageDetailReview.clear();
        remoteActions.close();
        leaveSupportCenter();
        leaveLiveMonitor();
        executor.shutdownNow();
        settingsPage.close();
        super.onDestroy();
    }
}
