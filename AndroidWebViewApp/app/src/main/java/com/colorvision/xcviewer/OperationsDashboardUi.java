package com.colorvision.xcviewer;

import android.app.Activity;
import android.content.res.ColorStateList;
import android.text.TextUtils;
import android.view.View;
import android.widget.Button;
import android.widget.LinearLayout;
import android.widget.TextView;

import androidx.core.widget.TextViewCompat;

import com.google.android.material.button.MaterialButton;
import com.google.android.material.button.MaterialButtonToggleGroup;
import com.google.android.material.card.MaterialCardView;

/** Shared Material components for the native operations action column. */
final class OperationsDashboardUi {
    private final Activity activity;
    private final ThemeManager themeManager;
    private final LinearLayout actions;

    OperationsDashboardUi(Activity activity, ThemeManager themeManager, LinearLayout actions) {
        this.activity = activity;
        this.themeManager = themeManager;
        this.actions = actions;
    }

    void clear() {
        actions.removeAllViews();
    }

    void addContent(View content) {
        actions.addView(content, new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT));
    }

    TextView addDashboardSection(String label) {
        TextView heading = new TextView(activity);
        heading.setText(label);
        TextViewCompat.setTextAppearance(heading, com.google.android.material.R.style.TextAppearance_Material3_TitleMedium);
        heading.setTextColor(themeManager.primaryTextColor());
        heading.setPadding(dp(4), dp(12), 0, dp(8));
        actions.addView(heading, new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT));
        return heading;
    }

    Button dashboardButton(String label, View.OnClickListener listener) {
        Button button = new MaterialButton(activity, null, com.google.android.material.R.attr.materialButtonOutlinedStyle);
        button.setText(label);
        button.setOnClickListener(listener);
        return button;
    }

    Button dashboardPrimaryButton(String label, View.OnClickListener listener) {
        Button button = new MaterialButton(activity);
        button.setText(label);
        button.setOnClickListener(listener);
        return button;
    }

    Button dashboardTonalButton(String label, View.OnClickListener listener) {
        Button button = new MaterialButton(
                activity, null, com.google.android.material.R.attr.materialButtonTonalStyle);
        button.setText(label);
        button.setOnClickListener(listener);
        return button;
    }

    Button dashboardDestructiveButton(String label, View.OnClickListener listener) {
        MaterialButton button = (MaterialButton) dashboardButton(label, listener);
        int error = themeManager.errorColor();
        button.setTextColor(error);
        button.setStrokeColor(ColorStateList.valueOf(error));
        return button;
    }

    LinearLayout createDashboardActionRow(Button left, Button right) {
        boolean stackButtons = AppResponsiveLayout.usesStackedButtonGrid(
                activity.getResources().getConfiguration().fontScale);
        return createDashboardActionRow(left, right, stackButtons);
    }

    private LinearLayout createDashboardActionRow(
            Button left, Button right, boolean stackButtons) {
        LinearLayout row = new LinearLayout(activity);
        row.setOrientation(stackButtons ? LinearLayout.VERTICAL : LinearLayout.HORIZONTAL);

        LinearLayout.LayoutParams leftParams = stackButtons
                ? new LinearLayout.LayoutParams(
                        LinearLayout.LayoutParams.MATCH_PARENT,
                        LinearLayout.LayoutParams.WRAP_CONTENT)
                : new LinearLayout.LayoutParams(
                        0, LinearLayout.LayoutParams.MATCH_PARENT, 1);
        leftParams.setMargins(0, 0, stackButtons ? 0 : dp(4), dp(4));
        row.addView(left, leftParams);

        LinearLayout.LayoutParams rightParams = stackButtons
                ? new LinearLayout.LayoutParams(
                        LinearLayout.LayoutParams.MATCH_PARENT,
                        LinearLayout.LayoutParams.WRAP_CONTENT)
                : new LinearLayout.LayoutParams(
                        0, LinearLayout.LayoutParams.MATCH_PARENT, 1);
        rightParams.setMargins(stackButtons ? 0 : dp(4), 0, 0, dp(4));
        row.addView(right, rightParams);
        return row;
    }

    void addDashboardTaskGroup(
            String heading, String supportingText, Button primaryAction, Button secondaryAction) {
        LinearLayout content = new LinearLayout(activity);
        content.setOrientation(LinearLayout.VERTICAL);
        content.setPadding(dp(16), dp(12), dp(16), dp(8));

        TextView headingView = new TextView(activity);
        headingView.setText(heading);
        TextViewCompat.setTextAppearance(headingView,
                com.google.android.material.R.style.TextAppearance_Material3_TitleSmall);
        headingView.setTextColor(themeManager.primaryTextColor());
        content.addView(headingView, new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT));

        TextView supportingView = new TextView(activity);
        supportingView.setText(supportingText);
        TextViewCompat.setTextAppearance(supportingView,
                com.google.android.material.R.style.TextAppearance_Material3_BodySmall);
        supportingView.setTextColor(themeManager.secondaryTextColor());
        supportingView.setPadding(0, dp(2), 0, dp(8));
        content.addView(supportingView, new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT));
        content.addView(createDashboardActionRow(primaryAction, secondaryAction),
                new LinearLayout.LayoutParams(
                        LinearLayout.LayoutParams.MATCH_PARENT,
                        LinearLayout.LayoutParams.WRAP_CONTENT));

        MaterialCardView card = new MaterialCardView(activity);
        card.setCardBackgroundColor(themeManager.cardBackgroundColor());
        card.addView(content, new MaterialCardView.LayoutParams(
                MaterialCardView.LayoutParams.MATCH_PARENT,
                MaterialCardView.LayoutParams.WRAP_CONTENT));
        LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        params.setMargins(0, 0, 0, dp(8));
        actions.addView(card, params);
    }

    TextView addDashboardInfoCard(String value) {
        TextView note = new TextView(activity);
        note.setText(value);
        TextViewCompat.setTextAppearance(note,
                com.google.android.material.R.style.TextAppearance_Material3_BodyMedium);
        note.setTextColor(themeManager.secondaryTextColor());
        note.setLineSpacing(0, 1.08f);
        note.setPadding(dp(16), dp(14), dp(16), dp(14));
        MaterialCardView card = new MaterialCardView(activity);
        card.setCardBackgroundColor(themeManager.cardBackgroundColor());
        card.addView(note, new MaterialCardView.LayoutParams(
                MaterialCardView.LayoutParams.MATCH_PARENT,
                MaterialCardView.LayoutParams.WRAP_CONTENT));
        LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        params.setMargins(0, 0, 0, dp(8));
        actions.addView(card, params);
        return note;
    }

    void addDashboardWideAction(Button button) {
        LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT);
        params.setMargins(0, 0, 0, dp(4));
        actions.addView(button, params);
    }

    void addDashboardActionRow(Button left, Button right) {
        addContent(createDashboardActionRow(left, right));
    }


    void addSegmentedChoices(
            String leftLabel,
            String rightLabel,
            boolean rightSelected,
            View.OnClickListener leftListener,
            View.OnClickListener rightListener) {
        MaterialButtonToggleGroup group = new MaterialButtonToggleGroup(activity);
        group.setSingleSelection(true);
        group.setSelectionRequired(true);
        MaterialButton left = segmentedButton(leftLabel);
        MaterialButton right = segmentedButton(rightLabel);
        group.addView(left, new LinearLayout.LayoutParams(
                0, LinearLayout.LayoutParams.WRAP_CONTENT, 1));
        group.addView(right, new LinearLayout.LayoutParams(
                0, LinearLayout.LayoutParams.WRAP_CONTENT, 1));
        group.check(rightSelected ? right.getId() : left.getId());
        group.addOnButtonCheckedListener((buttonGroup, checkedId, isChecked) -> {
            if (!isChecked) {
                return;
            }
            if (checkedId == left.getId()) {
                leftListener.onClick(left);
            } else if (checkedId == right.getId()) {
                rightListener.onClick(right);
            }
        });
        LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        params.setMargins(0, 0, 0, dp(4));
        actions.addView(group, params);
    }

    private MaterialButton segmentedButton(String label) {
        MaterialButton button = new MaterialButton(
                activity, null, com.google.android.material.R.attr.materialButtonOutlinedStyle);
        button.setId(View.generateViewId());
        button.setText(label);
        button.setMaxLines(1);
        button.setEllipsize(TextUtils.TruncateAt.END);
        return button;
    }

    private int dp(int value) {
        return Math.round(value * activity.getResources().getDisplayMetrics().density);
    }
}
