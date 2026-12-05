package com.colorvision.xcviewer;

import android.app.Activity;
import android.view.View;
import android.widget.Button;
import android.widget.LinearLayout;
import android.widget.TextView;

import androidx.core.widget.TextViewCompat;

import com.google.android.material.button.MaterialButton;
import com.google.android.material.card.MaterialCardView;

import java.text.SimpleDateFormat;
import java.util.Date;
import java.util.List;
import java.util.Locale;

/** Native local history and fleet history views. */
final class OperationsWatchHistoryView {
    private final Activity activity;
    private final AppPreferences preferences;
    private final ThemeManager themeManager;
    private final OperationsDashboardUi ui;
    private final LinearLayout actions;
    private final TextView state;
    private final TextView details;
    private final Host host;

    OperationsWatchHistoryView(Activity activity, AppPreferences preferences, ThemeManager themeManager,
            OperationsDashboardUi ui, LinearLayout actions, TextView state, TextView details, Host host) {
        this.activity = activity;
        this.preferences = preferences;
        this.themeManager = themeManager;
        this.ui = ui;
        this.actions = actions;
        this.state = state;
        this.details = details;
        this.host = host;
    }

    void showHistory() {
        List<OperationsWatchHistory.Entry> entries = preferences.getOperationsWatchHistory(
                System.currentTimeMillis());
        state.setText(entries.isEmpty()
                ? "还没有状态变更"
                : OperationsWatchHistory.label(entries.get(entries.size() - 1).state));
        String timeline = formatOperationsWatchHistory(entries);
        details.setText(timeline);
        actions.removeAllViews();

        Button refresh = new MaterialButton(activity);
        refresh.setText("刷新本机时间线");
        refresh.setOnClickListener(v -> host.reopenHistory());
        actions.addView(refresh, historyActionParams());

        Button share = new MaterialButton(activity);
        share.setText("分享脱敏时间线");
        share.setEnabled(!entries.isEmpty());
        share.setOnClickListener(v -> host.shareText(
                "ColorVision 运维时间线",
                "ColorVision 运维时间线\n\n" + timeline));
        actions.addView(share, historyActionParams());

        Button back = new MaterialButton(activity);
        back.setText(host.backLabel());
        back.setOnClickListener(v -> host.goBack());
        actions.addView(back, historyActionParams());
    }

    void showFleet(boolean issuesOnly) {
        OperationsFleetTimeline.Timeline timeline = OperationsFleetTimeline.build(
                preferences.getOperationsProfiles(),
                preferences.getOperationsHostId(),
                System.currentTimeMillis(),
                issuesOnly);
        state.setText(timeline.summary);
        details.setText("合并手机已有的近七天固定状态变化，不发起网络刷新。两分钟内恢复的短时连接波动会自动折叠，持续故障仍会保留。电脑名称只由本机档案补充，不写入状态记录，也不会发送给电脑或固定中继；本页不提供批量分享。");
        actions.removeAllViews();

        String issueFilterLabel = "只看需关注"
                + (timeline.issueEntryCount > 0 ? "（" + timeline.issueEntryCount + "）" : "");
        ui.addSegmentedChoices(
                "全部变化",
                issueFilterLabel,
                issuesOnly,
                v -> host.openFleet(false),
                v -> host.openFleet(true));
        ui.addDashboardActionRow(
                ui.dashboardButton("重新读取本机动态", v -> host.openFleet(issuesOnly)),
                ui.dashboardButton("返回电脑总览", v -> host.openConnections()));
        ui.addDashboardSection("状态变化");
        TextView timelineBody = new TextView(activity);
        timelineBody.setText(formatFleetTimeline(timeline));
        TextViewCompat.setTextAppearance(timelineBody, com.google.android.material.R.style.TextAppearance_Material3_BodyMedium);
        timelineBody.setTextColor(themeManager.primaryTextColor());
        timelineBody.setLineSpacing(0, 1.08f);
        timelineBody.setPadding(dp(16), dp(12), dp(16), dp(12));
        timelineBody.setTextIsSelectable(true);
        MaterialCardView timelineCard = new MaterialCardView(activity);
        timelineCard.addView(timelineBody, new MaterialCardView.LayoutParams(
                MaterialCardView.LayoutParams.MATCH_PARENT,
                MaterialCardView.LayoutParams.WRAP_CONTENT));
        LinearLayout.LayoutParams timelineParams = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        timelineParams.setMargins(0, 0, 0, dp(8));
        actions.addView(timelineCard, timelineParams);
    }

    private String formatFleetTimeline(OperationsFleetTimeline.Timeline timeline) {
        StringBuilder text = new StringBuilder();
        if (timeline.entries.isEmpty()) {
            text.append(timeline.issuesOnly
                    ? "最近七天没有需关注的电脑状态变化。"
                    : "后台守护或只读巡检尚未记录电脑状态变化。");
        } else {
            text.append(timeline.issuesOnly
                    ? "按时间倒序显示需关注变化"
                    : "按时间倒序显示全部状态变化");
            if (timeline.truncated()) {
                text.append(" · 最近 ").append(timeline.entries.size())
                        .append(" / ").append(timeline.matchingEntryCount).append(" 条");
            }
            SimpleDateFormat formatter = new SimpleDateFormat(
                    "MM-dd HH:mm:ss", Locale.getDefault());
            for (OperationsFleetTimeline.Entry entry : timeline.entries) {
                text.append("\n\n")
                        .append(formatter.format(new Date(entry.timestampMilliseconds)))
                        .append(" · ").append(entry.profileLabel)
                        .append("\n").append(OperationsWatchHistory.label(entry.state));
            }
        }
        return text.toString();
    }

    private String formatOperationsWatchHistory(List<OperationsWatchHistory.Entry> entries) {
        if (entries.isEmpty()) {
            return "后台守护只会在连接、恢复或需要关注的聚合状态确实变化时记录一条。";
        }
        SimpleDateFormat formatter = new SimpleDateFormat("MM-dd HH:mm:ss", Locale.getDefault());
        StringBuilder text = new StringBuilder();
        text.append("近 7 天状态变更 · 短时连接波动已合并 · 本机最多 40 条");
        for (int index = entries.size() - 1; index >= 0; index--) {
            OperationsWatchHistory.Entry entry = entries.get(index);
            text.append("\n")
                    .append(formatter.format(new Date(entry.timestampMilliseconds)))
                    .append(" · ")
                    .append(OperationsWatchHistory.label(entry.state));
        }
        text.append("\n\n仅保存时间与固定状态类别；不保存主机、端点、设备身份、告警正文、日志或检测数据。移除配对资料时一并清除。");
        return text.toString();
    }

    private LinearLayout.LayoutParams historyActionParams() {
        LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, dp(50));
        params.setMargins(0, 0, 0, dp(10));
        return params;
    }

    private int dp(int value) {
        return Math.round(value * activity.getResources().getDisplayMetrics().density);
    }

    interface Host {
        void reopenHistory();
        void openFleet(boolean issuesOnly);
        void openConnections();
        String backLabel();
        void goBack();
        void shareText(String subject, String report);
    }
}
