package com.colorvision.xcviewer;

import android.app.Activity;
import android.view.View;
import android.widget.FrameLayout;
import android.widget.ScrollView;

import com.google.android.material.dialog.MaterialAlertDialogBuilder;
import com.google.android.material.snackbar.Snackbar;

final class OperationsSettingsPage {
    private final Activity activity;
    private final AppPreferences preferences;
    private final ThemeManager theme;
    private final OperationsActivityLayout layout;
    private final Host host;
    private final NotificationSettingsController notifications;
    private final AndroidUpdateController updates;
    private ScrollView scroll;
    private Snackbar feedback;

    OperationsSettingsPage(Activity activity, AppPreferences preferences,
            ThemeManager theme, OperationsActivityLayout layout, Host host) {
        this.activity = activity;
        this.preferences = preferences;
        this.theme = theme;
        this.layout = layout;
        this.host = host;
        notifications = new NotificationSettingsController(activity, preferences,
                new NotificationSettingsController.Host() {
                    @Override
                    public void onSettingsChanged() {
                        refresh();
                    }

                    @Override
                    public void showFeedback(String text, boolean offerReminderAction) {
                        OperationsSettingsPage.this.showFeedback(text, offerReminderAction);
                    }
                });
        updates = new AndroidUpdateController(activity, new AndroidUpdateController.Host() {
            @Override
            public void onWorkStarted(String status, boolean determinate) {
                if (!host.isVisible()) {
                    return;
                }
                layout.settingsProgress.setIndeterminate(!determinate);
                if (determinate) {
                    layout.settingsProgress.setMax(100);
                    layout.settingsProgress.setProgressCompat(0, false);
                }
                layout.settingsProgress.setVisibility(View.VISIBLE);
                layout.title.setSubtitle(status);
            }

            @Override
            public void onProgress(int percent) {
                if (host.isVisible()) {
                    layout.settingsProgress.setProgressCompat(percent, true);
                }
            }

            @Override
            public void onWorkFinished() {
                if (host.isVisible()) {
                    layout.settingsProgress.setVisibility(View.GONE);
                }
                host.onUpdateFinished();
            }
        });
    }

    void open(int scrollY) {
        rebuild(scrollY);
    }

    void setVisible(boolean visible) {
        if (scroll != null) {
            scroll.setVisibility(visible ? View.VISIBLE : View.GONE);
        }
    }

    void refresh() {
        if (host.isVisible() && scroll != null) {
            rebuild(scroll.getScrollY());
        }
    }

    void onResume() {
        if (notifications.refreshOnResume()) {
            refresh();
        }
    }

    boolean onPermissionResult(int requestCode, String[] permissions, int[] results) {
        return notifications.handlePermissionResult(requestCode, permissions, results);
    }

    boolean onActivityResult(int requestCode) {
        return updates.handleActivityResult(requestCode);
    }

    void close() {
        updates.shutdown();
    }

    private void rebuild(int scrollY) {
        if (scroll != null) {
            layout.contentHost.removeView(scroll);
        }
        scroll = SettingsPageContent.create(activity, theme, model(), new SettingsPageContent.Handler() {
            @Override
            public void onComputerConnections() {
                host.openConnections();
            }

            @Override
            public void onAddComputer() {
                host.addComputer();
            }

            @Override
            public String onWatchChanged(boolean enabled) {
                setWatchEnabled(enabled);
                return watchPreferenceStatus(preferences.hasOperationsProfile(), enabled);
            }

            @Override
            public void onWatchStatus() {
                showWatchStatus();
            }

            @Override
            public void onNotificationPermission() {
                notifications.manage();
            }

            @Override
            public void onThemeMode() {
                theme.showThemeDialog(activity, MainActivity.TAB_SETTINGS);
            }

            @Override
            public void onAppUpdate() {
                updates.checkForUpdate();
            }
        }, preferences.getPendingOperationsPairing() == null ? null : host::continuePairing);
        scroll.setOnScrollChangeListener((view, x, y, oldX, oldY) -> host.rememberScroll(y));
        scroll.setVisibility(host.isVisible() ? View.VISIBLE : View.GONE);
        layout.contentHost.addView(scroll, 1, new FrameLayout.LayoutParams(
                FrameLayout.LayoutParams.MATCH_PARENT, FrameLayout.LayoutParams.MATCH_PARENT));
        host.onRebuilt(scroll, scrollY);
    }

    private SettingsPageContent.ViewModel model() {
        boolean paired = preferences.hasOperationsProfile();
        boolean watchEnabled = preferences.isOperationsWatchUserEnabled();
        return new SettingsPageContent.ViewModel(
                paired,
                paired ? preferences.getActiveOperationsProfileLabel() + " · 共 "
                        + preferences.getOperationsProfileCount() + " 台" : "",
                watchEnabled, watchPreferenceStatus(paired, watchEnabled), watchRuntime().summary,
                notifications.status(), theme.getThemeModeLabel(),
                "当前 " + updates.currentVersionName() + " · 签名校验");
    }

    private String watchPreferenceStatus(boolean paired, boolean enabled) {
        return OperationsWatchPreferencePolicy.status(paired, enabled, notifications.remindersAvailable(),
                preferences.getUsableOperationsProfileCount(),
                preferences.getOperationsAttentionNotificationsEnabledCount());
    }

    private OperationsWatchStatusPresentation.Presentation watchRuntime() {
        return OperationsWatchStatusPresentation.create(
                preferences.hasOperationsProfile(), preferences.isOperationsWatchUserEnabled(),
                preferences.getOperationsWatchState(), preferences.getActiveOperationsWatchCheckedAt(),
                System.currentTimeMillis());
    }

    private void showWatchStatus() {
        OperationsWatchStatusPresentation.Presentation presentation = watchRuntime();
        String fleet = OperationsWatchPreferencePolicy.fleetScopeDetails(
                preferences.getUsableOperationsProfileCount(),
                preferences.getOperationsAttentionNotificationsEnabledCount());
        MaterialAlertDialogBuilder dialog = new MaterialAlertDialogBuilder(activity)
                .setTitle("守护状态")
                .setMessage(presentation.details + (fleet.isEmpty() ? "" : "\n\n" + fleet))
                .setNegativeButton("查看时间线", (ignored, which) -> host.openWatchHistory());
        if (preferences.isOperationsWatchUserEnabled()) {
            dialog.setPositiveButton("立即检查", (ignored, which) -> {
                OperationsWatchService.refreshConnectionPreference(activity);
                showFeedback(preferences.getUsableOperationsProfileCount() > 1
                        ? "已请求检查当前电脑；其他电脑按后台轮巡更新"
                        : "已请求立即检查；守护将在后台更新状态", false);
                if (scroll != null) {
                    scroll.postDelayed(this::refresh, 2_000L);
                }
            });
        } else {
            dialog.setPositiveButton("开启持续守护", (ignored, which) -> setWatchEnabled(true));
        }
        dialog.show();
    }

    private void setWatchEnabled(boolean enabled) {
        preferences.saveOperationsWatchUserEnabled(enabled);
        if (enabled) {
            OperationsWatchService.start(activity);
            boolean reminders = notifications.remindersAvailable();
            showFeedback(OperationsWatchPreferencePolicy.enabledFeedback(
                            true, reminders, preferences.getUsableOperationsProfileCount(),
                            preferences.getOperationsAttentionNotificationsEnabledCount()),
                    OperationsWatchPreferencePolicy.shouldOfferReminderAction(true, reminders));
        } else {
            OperationsWatchService.stopForUserPreference(activity);
            showFeedback("持续守护已关闭；前台运维仍可使用", false);
        }
        if (scroll != null) {
            scroll.post(this::refresh);
        }
    }

    private void showFeedback(String message, boolean offerReminderAction) {
        if (feedback != null) {
            feedback.dismiss();
        }
        feedback = Snackbar.make(layout.snackbarHost, message, Snackbar.LENGTH_LONG);
        if (offerReminderAction) {
            feedback.setAction("开启提醒", view -> notifications.manage());
        }
        feedback.show();
    }

    interface Host {
        boolean isVisible();
        void openConnections();
        void addComputer();
        void continuePairing();
        void openWatchHistory();
        void rememberScroll(int scrollY);
        void onRebuilt(ScrollView scroll, int scrollY);
        void onUpdateFinished();
    }
}
