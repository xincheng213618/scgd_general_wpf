package com.colorvision.xcviewer;

import android.content.Context;
import android.content.res.Configuration;
import android.view.Gravity;
import android.view.View;
import android.widget.LinearLayout;
import android.widget.TextView;

import androidx.core.widget.TextViewCompat;

import com.google.android.material.button.MaterialButton;
import com.google.android.material.card.MaterialCardView;
import com.google.android.material.progressindicator.CircularProgressIndicator;

final class OperationsProblemCenterStatusView extends MaterialCardView {
    private static final int PAGE_AND_CARD_HORIZONTAL_PADDING_DP = 64;

    private final ThemeManager theme;
    private final CircularProgressIndicator progress;
    private final TextView title;
    private final TextView detail;
    private final MaterialButton retryButton;

    private OperationsProblemCenterStatusView(Context context, ThemeManager theme) {
        super(context);
        this.theme = theme;
        setCardBackgroundColor(theme.cardBackgroundColor());
        setCardElevation(0);
        setStrokeColor(theme.dividerColor());
        setStrokeWidth(dp(1));

        Configuration configuration = getResources().getConfiguration();
        boolean stacked = AppResponsiveLayout.usesStackedButtonGrid(configuration.fontScale)
                || AppResponsiveLayout.usesStackedControlRow(
                        configuration.screenWidthDp - PAGE_AND_CARD_HORIZONTAL_PADDING_DP,
                        configuration.fontScale);
        LinearLayout row = new LinearLayout(context);
        row.setOrientation(stacked ? LinearLayout.VERTICAL : LinearLayout.HORIZONTAL);
        row.setGravity(stacked ? Gravity.START : Gravity.CENTER_VERTICAL);
        row.setPaddingRelative(dp(16), dp(12), dp(16), dp(12));

        LinearLayout message = new LinearLayout(context);
        message.setOrientation(LinearLayout.HORIZONTAL);
        message.setGravity(Gravity.CENTER_VERTICAL);
        row.addView(message, new LinearLayout.LayoutParams(
                stacked ? LayoutParams.MATCH_PARENT : 0,
                LayoutParams.WRAP_CONTENT,
                stacked ? 0 : 1));

        progress = new CircularProgressIndicator(context);
        progress.setTrackThickness(dp(3));
        progress.setIndicatorSize(dp(20));
        progress.setIndicatorInset(0);
        progress.setIndeterminate(true);
        progress.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        LinearLayout.LayoutParams progressParams = new LinearLayout.LayoutParams(dp(20), dp(20));
        progressParams.setMarginEnd(dp(12));
        message.addView(progress, progressParams);

        LinearLayout text = new LinearLayout(context);
        text.setOrientation(LinearLayout.VERTICAL);
        message.addView(text, new LinearLayout.LayoutParams(0, LayoutParams.WRAP_CONTENT, 1));

        title = new TextView(context);
        TextViewCompat.setTextAppearance(title,
                com.google.android.material.R.style.TextAppearance_Material3_TitleSmall);
        title.setAccessibilityLiveRegion(View.ACCESSIBILITY_LIVE_REGION_POLITE);
        text.addView(title, new LinearLayout.LayoutParams(
                LayoutParams.MATCH_PARENT, LayoutParams.WRAP_CONTENT));

        detail = new TextView(context);
        TextViewCompat.setTextAppearance(detail,
                com.google.android.material.R.style.TextAppearance_Material3_BodyMedium);
        detail.setTextColor(theme.secondaryTextColor());
        LinearLayout.LayoutParams detailParams = new LinearLayout.LayoutParams(
                LayoutParams.MATCH_PARENT, LayoutParams.WRAP_CONTENT);
        detailParams.topMargin = dp(4);
        text.addView(detail, detailParams);

        retryButton = new MaterialButton(context, null,
                com.google.android.material.R.attr.materialButtonTonalStyle);
        retryButton.setText(R.string.operations_problem_center_retry);
        retryButton.setContentDescription(
                context.getString(R.string.operations_problem_center_retry_accessibility));
        retryButton.setMinHeight(dp(48));
        LinearLayout.LayoutParams retryParams = new LinearLayout.LayoutParams(
                LayoutParams.WRAP_CONTENT, LayoutParams.WRAP_CONTENT);
        if (stacked) {
            retryParams.gravity = Gravity.END;
            retryParams.topMargin = dp(4);
        } else {
            retryParams.setMarginStart(dp(12));
        }
        row.addView(retryButton, retryParams);
        addView(row, new LayoutParams(LayoutParams.MATCH_PARENT, LayoutParams.WRAP_CONTENT));
        clear();
    }

    static OperationsProblemCenterStatusView create(Context context, ThemeManager theme) {
        return new OperationsProblemCenterStatusView(context, theme);
    }

    void showLoading(boolean hasPrevious) {
        detail.setVisibility(GONE);
        retryButton.setVisibility(GONE);
        retryButton.setOnClickListener(null);
        progress.setVisibility(VISIBLE);
        setVisibility(VISIBLE);
        title.setTextColor(theme.primaryTextColor());
        title.setText(hasPrevious ? R.string.operations_problem_center_refreshing
                : R.string.operations_problem_center_loading);
    }

    void showError(boolean hasPrevious, String reason, Runnable retry) {
        boolean hasReason = reason != null && !reason.trim().isEmpty();
        detail.setText(hasReason ? reason : "");
        detail.setVisibility(hasReason ? VISIBLE : GONE);
        progress.setVisibility(GONE);
        retryButton.setOnClickListener(view -> retry.run());
        retryButton.setVisibility(VISIBLE);
        setVisibility(VISIBLE);
        title.setTextColor(theme.errorColor());
        title.setText(hasPrevious ? R.string.operations_problem_center_refresh_failed
                : R.string.operations_problem_center_load_failed);
    }

    void clear() {
        setVisibility(GONE);
        progress.setVisibility(GONE);
        retryButton.setOnClickListener(null);
    }

    private int dp(int value) {
        return Math.round(value * getResources().getDisplayMetrics().density);
    }
}
