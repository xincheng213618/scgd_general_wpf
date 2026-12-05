package com.colorvision.xcviewer;

import android.content.Context;
import android.util.TypedValue;
import android.view.Gravity;
import android.view.View;
import android.widget.ImageView;
import android.widget.LinearLayout;
import android.widget.TextView;

import androidx.core.widget.TextViewCompat;

import com.google.android.material.card.MaterialCardView;
import com.colorvision.xcviewer.OperationsDashboardStatusFormatter.Row;

import java.util.ArrayList;
import java.util.Collections;
import java.util.EnumMap;
import java.util.List;

final class OperationsDashboardStatusView {
    private final Context context;
    private final ThemeManager themeManager;
    private final LinearLayout actions;
    private final OperationsDashboardUi dashboardUi;
    private final EnumMap<Row, DashboardStatusRow> rows = new EnumMap<>(Row.class);
    private LinearLayout dashboardStatusContent;
    private TextView heading;
    private TextView caption;

    OperationsDashboardStatusView(Context context, ThemeManager themeManager,
            LinearLayout actions, OperationsDashboardUi dashboardUi) {
        this.context = context;
        this.themeManager = themeManager;
        this.actions = actions;
        this.dashboardUi = dashboardUi;
    }

    void reset() {
        rows.clear();
        dashboardStatusContent = null;
        heading = null;
        caption = null;
    }

    void build(boolean relay, boolean fresh, OpenRow open) {
        reset();
        heading = dashboardUi.addDashboardSection(OperationsDashboardStatusFormatter.sectionTitle(relay, fresh));
        for (Row row : Row.values()) {
            if (!relay || row != Row.APPLICATION) {
                rows.put(row, dashboardStatusRow(row.title, view -> open.open(row), row.actionLabel));
            }
        }
        caption = addDashboardStatusCard(
                OperationsDashboardStatusFormatter.sectionCaption(relay, fresh),
                new ArrayList<>(rows.values()));
    }

    boolean has(Row row) {
        return rows.containsKey(row);
    }

    void update(Row row, OperationsDashboardStatusFormatter.Item item) {
        updateDashboardStatus(rows.get(row), item);
    }

    void sort(boolean relay, boolean fresh) {
        if (dashboardStatusContent == null) {
            return;
        }
        List<DashboardStatusRow> ordered = new ArrayList<>(rows.values());
        Collections.sort(ordered, (left, right) -> OperationsDashboardStatusOrder.compare(left.item, right.item));
        int childCount = dashboardStatusContent.getChildCount();
        if (childCount > 1) {
            dashboardStatusContent.removeViews(1, childCount - 1);
        }
        addDashboardStatusRows(dashboardStatusContent, ordered);

        List<OperationsDashboardStatusFormatter.Item> items = new ArrayList<>();
        for (DashboardStatusRow row : ordered) {
            items.add(row.item);
        }
        int attentionCount = OperationsDashboardStatusOrder.attentionCount(items);
        heading.setText(OperationsDashboardStatusOrder.sectionTitle(relay, fresh, attentionCount));
        caption.setText(OperationsDashboardStatusOrder.sectionCaption(relay, fresh, attentionCount));
    }

    void updateChannel(boolean relay, boolean fresh) {
        if (heading != null && caption != null) {
            heading.setText(OperationsDashboardStatusFormatter.sectionTitle(relay, fresh));
            caption.setText(OperationsDashboardStatusFormatter.sectionCaption(relay, fresh));
        }
    }

    private DashboardStatusRow dashboardStatusRow(
            String title, View.OnClickListener listener, String actionLabel) {
        LinearLayout row = new LinearLayout(context);
        row.setOrientation(LinearLayout.HORIZONTAL);
        row.setGravity(Gravity.CENTER_VERTICAL);
        row.setMinimumHeight(dp(64));
        row.setPadding(dp(16), dp(8), dp(12), dp(8));
        row.setOnClickListener(listener);
        row.setClickable(true);
        row.setFocusable(true);
        TypedValue selectableBackground = new TypedValue();
        if (context.getTheme().resolveAttribute(
                android.R.attr.selectableItemBackground, selectableBackground, true)) {
            row.setBackgroundResource(selectableBackground.resourceId);
        }

        LinearLayout text = new LinearLayout(context);
        text.setOrientation(LinearLayout.VERTICAL);
        TextView titleView = new TextView(context);
        titleView.setText(title);
        TextViewCompat.setTextAppearance(titleView,
                com.google.android.material.R.style.TextAppearance_Material3_LabelMedium);
        titleView.setTextColor(themeManager.secondaryTextColor());
        titleView.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        text.addView(titleView, new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT));

        TextView summaryView = new TextView(context);
        TextViewCompat.setTextAppearance(summaryView,
                com.google.android.material.R.style.TextAppearance_Material3_BodyLarge);
        summaryView.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        text.addView(summaryView, new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT));
        row.addView(text, new LinearLayout.LayoutParams(
                0, LinearLayout.LayoutParams.WRAP_CONTENT, 1));

        ImageView arrow = new ImageView(context);
        arrow.setImageResource(R.drawable.ic_chevron_right_24);
        arrow.setColorFilter(themeManager.secondaryTextColor());
        arrow.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        row.addView(arrow, new LinearLayout.LayoutParams(dp(24), dp(24)));

        OperationsDashboardStatusFormatter.Item loading =
                OperationsDashboardStatusFormatter.loading(title);
        DashboardStatusRow result = new DashboardStatusRow(
                row, titleView, summaryView, actionLabel, loading);
        updateDashboardStatus(result, loading);
        return result;
    }

    private TextView addDashboardStatusCard(String caption, List<DashboardStatusRow> statusRows) {
        LinearLayout content = new LinearLayout(context);
        content.setOrientation(LinearLayout.VERTICAL);
        dashboardStatusContent = content;

        TextView captionView = new TextView(context);
        captionView.setText(caption);
        TextViewCompat.setTextAppearance(captionView,
                com.google.android.material.R.style.TextAppearance_Material3_BodySmall);
        captionView.setTextColor(themeManager.secondaryTextColor());
        captionView.setPadding(dp(16), dp(12), dp(16), dp(10));
        content.addView(captionView, new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT));

        addDashboardStatusRows(content, statusRows);

        MaterialCardView card = new MaterialCardView(context);
        card.setCardBackgroundColor(themeManager.cardBackgroundColor());
        card.addView(content, new MaterialCardView.LayoutParams(
                MaterialCardView.LayoutParams.MATCH_PARENT,
                MaterialCardView.LayoutParams.WRAP_CONTENT));
        LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        params.setMargins(0, 0, 0, dp(8));
        actions.addView(card, params);
        return captionView;
    }

    private void updateDashboardStatus(
            DashboardStatusRow row, OperationsDashboardStatusFormatter.Item item) {
        if (row == null || item == null) {
            return;
        }
        row.title.setText(item.title);
        row.summary.setText(item.summary);
        row.summary.setTextColor(dashboardStatusColor(item.tone));
        row.container.setContentDescription(item.accessibilityLabel(row.actionLabel));
        row.item = item;
    }

    private void addDashboardStatusRows(
            LinearLayout content, List<DashboardStatusRow> statusRows) {
        for (int index = 0; index < statusRows.size(); index++) {
            content.addView(statusRows.get(index).container, new LinearLayout.LayoutParams(
                    LinearLayout.LayoutParams.MATCH_PARENT,
                    LinearLayout.LayoutParams.WRAP_CONTENT));
            if (index < statusRows.size() - 1) {
                View divider = new View(context);
                divider.setBackgroundColor(themeManager.dividerColor());
                LinearLayout.LayoutParams dividerParams = new LinearLayout.LayoutParams(
                        LinearLayout.LayoutParams.MATCH_PARENT, 1);
                dividerParams.setMargins(dp(16), 0, 0, 0);
                content.addView(divider, dividerParams);
            }
        }
    }

    private int dashboardStatusColor(int tone) {
        if (tone == OperationsDashboardStatusFormatter.TONE_ACTIVE) {
            return themeManager.primaryColor();
        }
        if (tone == OperationsDashboardStatusFormatter.TONE_ATTENTION) {
            return themeManager.errorColor();
        }
        if (tone == OperationsDashboardStatusFormatter.TONE_MUTED) {
            return themeManager.secondaryTextColor();
        }
        return themeManager.primaryTextColor();
    }

    private int dp(int value) {
        return Math.round(value * context.getResources().getDisplayMetrics().density);
    }

    interface OpenRow {
        void open(Row row);
    }

    private static final class DashboardStatusRow {
        final LinearLayout container;
        final TextView title;
        final TextView summary;
        final String actionLabel;
        OperationsDashboardStatusFormatter.Item item;

        DashboardStatusRow(LinearLayout container, TextView title, TextView summary,
                String actionLabel, OperationsDashboardStatusFormatter.Item item) {
            this.container = container;
            this.title = title;
            this.summary = summary;
            this.actionLabel = actionLabel;
            this.item = item;
        }
    }
}
