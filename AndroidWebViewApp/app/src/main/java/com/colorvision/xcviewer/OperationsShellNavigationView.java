package com.colorvision.xcviewer;

import android.content.Context;
import android.os.Bundle;
import android.view.Gravity;
import android.widget.ScrollView;

import com.google.android.material.bottomnavigation.BottomNavigationView;
import com.google.android.material.navigation.NavigationBarView;
import com.google.android.material.navigationrail.NavigationRailView;

/** Keeps the responsive navigation bar and top-level scroll positions in sync with the route. */
final class OperationsShellNavigationView {
    private static final int NAV_OVERVIEW = 2001;
    static final int NAV_PROBLEMS = 2002;
    private static final int NAV_TOOLS = 2003;
    private static final int NAV_SETTINGS = 2004;
    private static final String STATE_SCROLL_OVERVIEW = "operations_scroll_overview";
    private static final String STATE_SCROLL_PROBLEMS = "operations_scroll_problems";
    private static final String STATE_SCROLL_TOOLS = "operations_scroll_tools";
    private static final String STATE_SCROLL_SETTINGS = "operations_scroll_settings";

    private final OperationsShellNavigator navigator;
    private final OperationsTopLevelState positions = new OperationsTopLevelState();
    private NavigationBarView navigationBar;
    private ScrollView dashboardScroll;
    private ScrollView settingsScroll;
    private boolean selecting;
    private boolean restoringScroll;

    OperationsShellNavigationView(OperationsShellNavigator navigator) {
        this.navigator = navigator;
    }

    NavigationBarView createBar(Context context, ThemeManager theme, boolean rail) {
        navigationBar = rail ? new NavigationRailView(context) : new BottomNavigationView(context);
        navigationBar.setBackgroundColor(theme.bottomNavBackgroundColor());
        navigationBar.setLabelVisibilityMode(NavigationBarView.LABEL_VISIBILITY_LABELED);
        if (navigationBar instanceof NavigationRailView) {
            ((NavigationRailView) navigationBar).setMenuGravity(Gravity.CENTER);
        }
        navigationBar.getMenu().add(0, NAV_OVERVIEW, 0, "概览").setIcon(R.drawable.ic_devices_24);
        navigationBar.getMenu().add(0, NAV_PROBLEMS, 1, "问题").setIcon(R.drawable.ic_report_problem_24);
        navigationBar.getMenu().add(0, NAV_TOOLS, 2, "工具").setIcon(R.drawable.ic_build_24);
        navigationBar.getMenu().add(0, NAV_SETTINGS, 3, "设置").setIcon(R.drawable.ic_settings_24);
        navigationBar.setSelectedItemId(NAV_OVERVIEW);
        navigationBar.setOnItemSelectedListener(item -> selecting || navigator.selectTopLevel(route(item.getItemId())));
        navigationBar.setOnItemReselectedListener(item -> {
            String selected = route(item.getItemId());
            resetScroll(selected);
            if (navigator.reselectTopLevel(selected)) {
                if (OperationsDestinationState.SETTINGS.equals(selected)) {
                    if (settingsScroll != null) {
                        settingsScroll.smoothScrollTo(0, 0);
                    }
                } else {
                    scrollDashboardToTop();
                }
            }
        });
        return navigationBar;
    }

    void setDashboardScroll(ScrollView value) {
        dashboardScroll = value;
    }

    void setSettingsScroll(ScrollView value) {
        settingsScroll = value;
    }

    void sync() {
        if (navigationBar == null) {
            return;
        }
        int selected = tab(navigator.selectedTopLevel());
        if (navigationBar.getSelectedItemId() != selected) {
            selecting = true;
            try {
                navigationBar.setSelectedItemId(selected);
            } finally {
                selecting = false;
            }
        }
    }

    void rememberScroll(String destination, int scrollY) {
        if (!restoringScroll) {
            positions.rememberScroll(destination, scrollY);
        }
    }

    int scrollY(String destination) {
        return positions.scrollY(destination);
    }

    void resetScroll(String destination) {
        positions.resetScroll(destination);
    }

    void rememberVisibleScroll() {
        String destination = navigator.destination();
        ScrollView scroll = scrollFor(destination);
        if (scroll != null) {
            rememberScroll(destination, scroll.getScrollY());
        }
    }

    void scrollDashboardToTop() {
        ScrollView scroll = dashboardScroll;
        if (scroll != null) {
            scroll.post(() -> scrollWithoutRemembering(scroll, 0));
        }
    }

    void restoreScroll(String destination) {
        restoreScroll(destination, positions.scrollY(destination));
    }

    void restoreScroll(String destination, int scrollY) {
        String normalized = OperationsDestinationState.normalize(destination);
        ScrollView scroll = scrollFor(normalized);
        if (scroll != null) {
            scroll.post(() -> {
                if (normalized.equals(navigator.destination()) && scroll == scrollFor(normalized)) {
                    scrollWithoutRemembering(scroll, scrollY);
                }
            });
        }
    }

    private ScrollView scrollFor(String destination) {
        if (OperationsDestinationState.SETTINGS.equals(destination)) {
            return settingsScroll;
        }
        return OperationsTopLevelState.isDashboardTopLevel(destination) ? dashboardScroll : null;
    }

    private void scrollWithoutRemembering(ScrollView view, int y) {
        restoringScroll = true;
        try {
            view.scrollTo(0, Math.max(0, y));
        } finally {
            restoringScroll = false;
        }
    }

    void restoreState(Bundle state) {
        positions.rememberScroll(OperationsDestinationState.OVERVIEW, state.getInt(STATE_SCROLL_OVERVIEW, 0));
        positions.rememberScroll(OperationsDestinationState.TRIAGE, state.getInt(STATE_SCROLL_PROBLEMS, 0));
        positions.rememberScroll(OperationsDestinationState.TOOLS, state.getInt(STATE_SCROLL_TOOLS, 0));
        positions.rememberScroll(OperationsDestinationState.SETTINGS, state.getInt(STATE_SCROLL_SETTINGS, 0));
    }

    void saveState(Bundle state) {
        rememberVisibleScroll();
        state.putInt(STATE_SCROLL_OVERVIEW, positions.scrollY(OperationsDestinationState.OVERVIEW));
        state.putInt(STATE_SCROLL_PROBLEMS, positions.scrollY(OperationsDestinationState.TRIAGE));
        state.putInt(STATE_SCROLL_TOOLS, positions.scrollY(OperationsDestinationState.TOOLS));
        state.putInt(STATE_SCROLL_SETTINGS, positions.scrollY(OperationsDestinationState.SETTINGS));
    }

    private static String route(int tab) {
        switch (tab) {
            case NAV_PROBLEMS: return OperationsDestinationState.TRIAGE;
            case NAV_TOOLS: return OperationsDestinationState.TOOLS;
            case NAV_SETTINGS: return OperationsDestinationState.SETTINGS;
            case NAV_OVERVIEW: return OperationsDestinationState.OVERVIEW;
            default: return "";
        }
    }

    private static int tab(String route) {
        switch (route) {
            case OperationsDestinationState.TRIAGE: return NAV_PROBLEMS;
            case OperationsDestinationState.TOOLS: return NAV_TOOLS;
            case OperationsDestinationState.SETTINGS: return NAV_SETTINGS;
            default: return NAV_OVERVIEW;
        }
    }
}
