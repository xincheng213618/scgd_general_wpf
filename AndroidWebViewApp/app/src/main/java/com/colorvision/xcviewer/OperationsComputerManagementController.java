package com.colorvision.xcviewer;

import android.app.Activity;
import android.text.TextUtils;
import android.view.Gravity;
import android.view.View;
import android.widget.Button;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.ProgressBar;
import android.widget.TextView;
import android.widget.Toast;

import androidx.core.widget.TextViewCompat;

import com.google.android.material.card.MaterialCardView;
import com.google.android.material.dialog.MaterialAlertDialogBuilder;

import java.util.List;

/** Renders Connections and coordinates computer management actions. */
final class OperationsComputerManagementController {
    private final Activity activity;
    private final AppPreferences preferences;
    private final ThemeManager themeManager;
    private final OperationsForegroundConnectionController connection;
    private final OperationsDashboardUi ui;
    private final LinearLayout actions;
    private final TextView state;
    private final TextView details;
    private final ProgressBar progress;
    private final Host host;
    private OperationsConnectionContent.SummaryView connectionSummaryView;

    OperationsComputerManagementController(Activity activity, AppPreferences preferences, ThemeManager themeManager,
            OperationsForegroundConnectionController connection, OperationsDashboardUi ui, LinearLayout actions,
            TextView state, TextView details, ProgressBar progress, Host host) {
        this.activity = activity;
        this.preferences = preferences;
        this.themeManager = themeManager;
        this.connection = connection;
        this.ui = ui;
        this.actions = actions;
        this.state = state;
        this.details = details;
        this.progress = progress;
        this.host = host;
    }

    void showOverview() {
        boolean relayPreferred = OperationsConnectionPreference.prefersRelay(
                preferences.getOperationsConnectionPreference());
        List<OperationsProfileRegistry.Profile> profiles = preferences.getOperationsProfiles();
        String activeHostId = preferences.getOperationsHostId();
        String activeRevision = revisionOf(profiles, activeHostId);
        long nowMilliseconds = System.currentTimeMillis();
        OperationsFleetOverview.Assessment fleet = OperationsFleetOverview.assess(
                profiles, nowMilliseconds);
        int profileCount = profiles.size();
        OperationsConnectionOverviewProbe.Result checking =
                OperationsConnectionOverviewProbe.checking();
        state.setText(OperationsConnectionOverview.pageStatus(checking));
        details.setText(OperationsConnectionOverview.summary(
                preferences.getActiveOperationsProfileLabel(),
                relayPreferred ? "固定中继" : "现场直连",
                checking,
                profileCount,
                OperationsProfileRegistry.MAX_PROFILES));
        ui.clear();

        ui.addDashboardSection("当前连接");
        connectionSummaryView = OperationsConnectionContent.createSummary(
                activity,
                themeManager,
                connectionPresentation(checking));
        actions.addView(connectionSummaryView.view, new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT));

        ui.addDashboardSection("电脑管理");
        if (preferences.getPendingOperationsPairing() != null) {
            ui.addDashboardWideAction(host.primaryButton(
                    "继续配对", view -> host.continuePairing()));
        }
        actions.addView(OperationsConnectionContent.createManagement(
                activity,
                themeManager,
                OperationsProfileRegistry.MAX_PROFILES,
                new OperationsConnectionContent.Handler() {
                    @Override
                    public void onRenameComputer() {
                        promptRenameOperationsProfile(
                                preferences.getOperationsHostId(),
                                host::reopenOverview);
                    }

                    @Override
                    public void onAddComputer() {
                        host.startPairingScan();
                    }

                    @Override
                    public void onPairingHelp() {
                        PairingHelpDialog.show(
                                activity,
                                host::startPairingScan);
                    }
                }), new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT));

        if (OperationsConnectionOverview.showsFleetTools(profileCount)) {
            ui.addDashboardSection("电脑");
            if (fleet.hasPriorityAction()) {
                ui.addDashboardWideAction(ui.dashboardButton(
                        fleet.priorityButtonLabel, v -> openFleetPriority(fleet)));
            }
            for (OperationsProfileRegistry.Profile profile : profiles) {
                addOperationsProfileWideAction(operationsProfileButton(
                        profile, nowMilliseconds));
            }
            ui.addDashboardWideAction(ui.dashboardButton(
                    "查看全部电脑动态", v -> host.openFleetTimeline()));
        }

        ui.addDashboardSection("异常提醒范围");
        actions.addView(OperationsConnectionContent.createAttentionNotifications(
                activity,
                themeManager,
                profiles,
                activeHostId,
                (hostId, enabled) -> setOperationsProfileAttentionNotificationsEnabled(
                        hostId, revisionOf(profiles, hostId), enabled)),
                new LinearLayout.LayoutParams(
                        LinearLayout.LayoutParams.MATCH_PARENT,
                        LinearLayout.LayoutParams.WRAP_CONTENT));
        ui.addDashboardInfoCard("这里只控制每台电脑的异常提醒范围。持续守护总开关与 Android "
                + "通知权限仍在设置页；暂停后后台状态记录、手动巡检和问题中心继续可用。");

        ui.addDashboardSection(OperationsConnectionOverview.showsFleetTools(profileCount)
                ? "检查与巡检" : "检查连接");
        if (OperationsConnectionOverview.showsFleetTools(profileCount)) {
            ui.addDashboardActionRow(
                    host.primaryButton(
                            "运行现场连接自检", v -> host.runConnectionSelfCheck()),
                    ui.dashboardButton("只读巡检全部电脑", v -> host.refreshFleet()));
        } else {
            ui.addDashboardWideAction(host.primaryButton(
                    "运行现场连接自检", v -> host.runConnectionSelfCheck()));
        }

        ui.addDashboardSection("连接偏好");
        ui.addSegmentedChoices(
                "现场直连优先",
                "固定中继优先",
                relayPreferred,
                v -> selectConnectionPreference(activeHostId, activeRevision, OperationsConnectionPreference.DIRECT),
                v -> selectConnectionPreference(activeHostId, activeRevision, OperationsConnectionPreference.RELAY));

        ui.addDashboardSection("安全说明");
        ui.addDashboardInfoCard(OperationsConnectionOverview.connectionNote());
        ui.addDashboardSection("移除电脑");
        ui.addDashboardInfoCard(OperationsConnectionOverview.removalNote());
        ui.addDashboardWideAction(ui.dashboardDestructiveButton(
                "移除当前电脑配对", v -> confirmClearProfile()));
        probeConnectionPreference(relayPreferred);
    }

    private void selectConnectionPreference(String hostId, String pairingRevision, String connectionPreference) {
        if (!preferences.isActiveOperationsPairing(hostId, pairingRevision)) {
            host.reopenOverview();
            return;
        }
        String normalized = OperationsConnectionPreference.normalize(connectionPreference);
        preferences.saveOperationsConnectionPreference(normalized);
        OperationsWatchService.refreshConnectionPreference(activity);
        Toast.makeText(activity,
                OperationsConnectionPreference.prefersRelay(normalized)
                        ? "已设为固定中继优先"
                        : "已设为现场直连优先",
                Toast.LENGTH_SHORT).show();
        host.onConnectionPreferenceChanged();
    }

    private boolean setOperationsProfileAttentionNotificationsEnabled(
            String hostId, String pairingRevision, boolean enabled) {
        if (!sameRevision(hostId, pairingRevision)) {
            return preferences.isOperationsProfileAttentionNotificationsEnabled(hostId);
        }
        boolean changed = preferences.saveOperationsProfileAttentionNotificationsEnabled(
                hostId, enabled);
        boolean actual = preferences.isOperationsProfileAttentionNotificationsEnabled(hostId);
        if (!changed) {
            return actual;
        }
        String label = preferences.getOperationsProfileLabel(hostId);
        if (!enabled) {
            OperationsWatchService.dismissAttentionNotification(activity, hostId);
            Toast.makeText(activity,
                    "已暂停" + label + "的异常提醒；后台状态记录仍保留",
                    Toast.LENGTH_LONG).show();
        } else {
            String message = host.attentionRemindersAvailable()
                    ? "已恢复" + label + "的异常提醒；后续新证据会再次提醒"
                    : "已允许" + label + "提醒；还需在设置中开启系统运维提醒";
            Toast.makeText(activity, message, Toast.LENGTH_LONG).show();
        }
        return actual;
    }

    private void probeConnectionPreference(boolean relayPreferred) {
        connection.readOverview(relayPreferred, new OperationsForegroundConnectionController.PageListener<>() {
            @Override
            public void completed(OperationsProfileRegistry.Profile target,
                    OperationsConnectionOverviewProbe.Result result) {
                applyConnectionPreferenceProbe(target, result);
            }

            @Override
            public void failed(Exception error) {
                progress.setVisibility(View.GONE);
                state.setText(OperationsErrorPresentation.readable(error));
            }

            @Override
            public void pairingChanged() {
                host.reopenOverview();
            }
        });
    }

    private void applyConnectionPreferenceProbe(
            OperationsProfileRegistry.Profile target,
            OperationsConnectionOverviewProbe.Result result) {
        progress.setVisibility(View.GONE);
        if (result.revoked) {
            host.revokeProfile(target);
            return;
        }
        boolean relayPreferred = OperationsConnectionPreference.prefersRelay(
                preferences.getOperationsConnectionPreference());
        state.setText(OperationsConnectionOverview.pageStatus(result));
        details.setText(OperationsConnectionOverview.summary(
                preferences.getActiveOperationsProfileLabel(),
                relayPreferred ? "固定中继" : "现场直连",
                result,
                preferences.getOperationsProfiles().size(),
                OperationsProfileRegistry.MAX_PROFILES));
        if (connectionSummaryView != null) {
            connectionSummaryView.render(connectionPresentation(result));
        }
    }

    private OperationsConnectionPresentation.ViewModel connectionPresentation(
            OperationsConnectionOverviewProbe.Result result) {
        boolean relayPreferred = OperationsConnectionPreference.prefersRelay(
                preferences.getOperationsConnectionPreference());
        return OperationsConnectionPresentation.from(
                preferences.getActiveOperationsProfileLabel(),
                relayPreferred ? "固定中继" : "现场直连",
                result,
                preferences.getOperationsProfiles().size(),
                OperationsProfileRegistry.MAX_PROFILES);
    }

    private View operationsProfileButton(
            OperationsProfileRegistry.Profile profile,
            long nowMilliseconds) {
        boolean current = profile.hostId.equals(preferences.getOperationsHostId());
        String profileLabel = preferences.getOperationsProfileLabel(profile.hostId);
        String summary = OperationsProfileOverview.summary(
                profile.watchHistory, profile.watchCheckedAt, profile.revoked, nowMilliseconds);
        String heading = profileLabel + (current ? "（当前）" : "");
        if (current && !profile.revoked) {
            TextView currentProfile = new TextView(activity);
            currentProfile.setText(activity.getString(
                    R.string.operations_profile_current_summary, heading, summary));
            TextViewCompat.setTextAppearance(currentProfile,
                    com.google.android.material.R.style.TextAppearance_Material3_BodyMedium);
            currentProfile.setTextColor(themeManager.onPrimaryContainerColor());
            currentProfile.setGravity(Gravity.START | Gravity.CENTER_VERTICAL);
            currentProfile.setPadding(dp(16), dp(6), dp(12), dp(6));
            currentProfile.setMaxLines(2);
            currentProfile.setEllipsize(TextUtils.TruncateAt.END);
            MaterialCardView currentCard = new MaterialCardView(activity);
            currentCard.setCardBackgroundColor(themeManager.primaryContainerColor());
            currentCard.setContentDescription(profileLabel + "，当前电脑，" + summary);
            currentCard.addView(currentProfile, new MaterialCardView.LayoutParams(
                    MaterialCardView.LayoutParams.MATCH_PARENT,
                    MaterialCardView.LayoutParams.MATCH_PARENT));
            return currentCard;
        }
        Button button = ui.dashboardButton(heading + "\n" + summary, v -> {
            if (!sameRevision(profile.hostId, profile.pairingRevision)) {
                return;
            }
            if (profile.revoked) {
                confirmRemoveOperationsProfile(profile.hostId, profileLabel);
            } else {
                host.switchProfile(profile.hostId, profile.pairingRevision);
            }
        });
        button.setMaxLines(2);
        button.setEllipsize(TextUtils.TruncateAt.END);
        button.setGravity(Gravity.START | Gravity.CENTER_VERTICAL);
        button.setPadding(dp(12), dp(4), dp(8), dp(4));
        button.setContentDescription(profileLabel
                + (current ? "，当前电脑，" : profile.revoked ? "，点按移除，" : "，点按切换，")
                + summary);
        return button;
    }

    private void openFleetPriority(OperationsFleetOverview.Assessment fleet) {
        OperationsFleetOverview.Assessment current = OperationsFleetOverview.assess(
                preferences.getOperationsProfiles(), System.currentTimeMillis());
        if (!fleet.priorityHostId.equals(current.priorityHostId)
                || !fleet.priorityAction.equals(current.priorityAction)) {
            host.reopenOverview();
            Toast.makeText(activity, "电脑队列已更新，请确认新的首要电脑",
                    Toast.LENGTH_LONG).show();
            return;
        }
        if (OperationsFleetOverview.ACTION_REMOVE.equals(current.priorityAction)) {
            confirmRemoveOperationsProfile(current.priorityHostId, current.priorityLabel);
            return;
        }
        if (!OperationsFleetOverview.ACTION_OPEN.equals(current.priorityAction)) {
            return;
        }
        OperationsFleetOverview.Problem problem = current.findProblem(
                current.priorityHostId);
        if (problem == null) {
            host.reopenOverview();
            return;
        }
        host.openFleetProblem(problem);
    }

    private void addOperationsProfileWideAction(View button) {
        button.setMinimumHeight(dp(64));
        LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT);
        params.setMargins(0, 0, 0, dp(4));
        actions.addView(button, params);
    }

    void promptRenameOperationsProfile(String hostId, Runnable afterSave) {
        String pairingRevision = savedRevision(hostId);
        List<OperationsProfileRegistry.Profile> profiles = preferences.getOperationsProfiles();
        String storedLabel = "";
        for (OperationsProfileRegistry.Profile profile : profiles) {
            if (profile.hostId.equals(hostId)) {
                storedLabel = profile.label;
                break;
            }
        }
        EditText input = new EditText(activity);
        input.setSingleLine(true);
        input.setMaxLines(1);
        input.setText(storedLabel);
        input.setHint("例如：一号线 AOI");
        new MaterialAlertDialogBuilder(activity)
                .setTitle("命名电脑")
                .setMessage("名称只保存在这台手机，不会发送给电脑或固定中继。最多 20 个字符。")
                .setView(input)
                .setNegativeButton("取消", null)
                .setPositiveButton("保存", (dialog, which) -> {
                    if (!sameRevision(hostId, pairingRevision)) {
                        return;
                    }
                    preferences.renameOperationsProfile(hostId, input.getText().toString());
                    afterSave.run();
                })
                .show();
    }

    private void confirmClearProfile() {
        String hostId = preferences.getOperationsHostId();
        String pairingRevision = savedRevision(hostId);
        new MaterialAlertDialogBuilder(activity)
                .setTitle("移除本机配对资料")
                .setMessage("仅删除当前电脑在手机中的设备密钥、证书指纹和端点记录。其他已配对电脑不受影响；电脑端的设备授权仍需单独撤销。")
                .setNegativeButton("取消", null)
                .setPositiveButton("确认移除", (dialog, which) -> removeProfile(hostId, pairingRevision))
                .show();
    }

    void confirmRemoveOperationsProfile(String hostId, String label) {
        String pairingRevision = savedRevision(hostId);
        new MaterialAlertDialogBuilder(activity)
                .setTitle("移除" + label)
                .setMessage("将删除这台电脑在手机中的独立密钥、证书指纹、时间线和最近任务。其他电脑不受影响。")
                .setNegativeButton("取消", null)
                .setPositiveButton("确认移除",
                        (dialog, which) -> removeProfile(hostId, pairingRevision))
                .show();
    }

    private void removeProfile(String hostId, String pairingRevision) {
        host.removeProfile(hostId, pairingRevision);
    }

    private boolean sameRevision(String hostId, String expected) {
        if (expected != null && expected.equals(savedRevision(hostId))) {
            return true;
        }
        Toast.makeText(activity, "这台电脑的配对资料已变化，请重新确认", Toast.LENGTH_LONG).show();
        return false;
    }

    private String savedRevision(String hostId) {
        return preferences.getStoredOperationsPairingRevision(hostId);
    }

    private static String revisionOf(List<OperationsProfileRegistry.Profile> profiles, String hostId) {
        for (OperationsProfileRegistry.Profile profile : profiles) {
            if (profile.hostId.equals(hostId)) {
                return profile.pairingRevision;
            }
        }
        return null;
    }

    private int dp(int value) {
        return Math.round(value * activity.getResources().getDisplayMetrics().density);
    }

    interface Host {
        Button primaryButton(String label, View.OnClickListener listener);
        boolean attentionRemindersAvailable();
        void reopenOverview();
        void continuePairing();
        void startPairingScan();
        void switchProfile(String hostId, String pairingRevision);
        void removeProfile(String hostId, String pairingRevision);
        void openFleetProblem(OperationsFleetOverview.Problem problem);
        void openFleetTimeline();
        void runConnectionSelfCheck();
        void refreshFleet();
        void onConnectionPreferenceChanged();
        void revokeProfile(OperationsProfileRegistry.Profile profile);
    }
}
