package com.colorvision.xcviewer;

import android.content.Context;
import android.content.Intent;
import android.os.SystemClock;
import android.view.Menu;
import android.view.MenuItem;
import android.view.View;
import android.view.ViewGroup;
import android.widget.EditText;
import android.widget.TextView;

import androidx.test.core.app.ActivityScenario;
import androidx.test.ext.junit.runners.AndroidJUnit4;
import androidx.test.platform.app.InstrumentationRegistry;

import com.google.android.material.appbar.MaterialToolbar;
import com.google.android.material.navigation.NavigationBarView;

import org.json.JSONArray;
import org.json.JSONObject;
import org.junit.Test;
import org.junit.runner.RunWith;

import java.io.BufferedReader;
import java.io.IOException;
import java.io.InputStream;
import java.io.InputStreamReader;
import java.io.OutputStream;
import java.net.InetAddress;
import java.net.Socket;
import java.nio.charset.StandardCharsets;
import java.security.KeyStore;
import java.security.MessageDigest;
import java.util.ArrayList;
import java.util.List;
import java.util.Locale;
import java.util.UUID;
import java.util.concurrent.BlockingQueue;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.LinkedBlockingQueue;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.concurrent.atomic.AtomicLong;
import java.util.concurrent.atomic.AtomicReference;

import javax.net.ssl.KeyManagerFactory;
import javax.net.ssl.SSLContext;
import javax.net.ssl.SSLServerSocket;

import static com.colorvision.xcviewer.OperationsInstrumentedViews.clickText;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotEquals;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertSame;
import static org.junit.Assert.assertTrue;
import static org.junit.Assume.assumeTrue;

@RunWith(AndroidJUnit4.class)
public final class OperationsProblemCenterInstrumentedTest {
    private static final String OLD_FINDING = "上一轮的测试证据";
    private static final String CURRENT_FINDING = "当前轮的测试证据";

    @Test
    public void stalePairingRemovalRetainsReplacementAndOnlyDisposesConfirmedIdentity() {
        Context target = InstrumentationRegistry.getInstrumentation().getTargetContext();
        AppPreferences preferences = new AppPreferences(target);
        assumeTrue("Use an isolated emulator with no paired computers",
                preferences.getOperationsProfileCount() == 0);
        String hostId = testHostId();
        String pin = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        try {
            assertTrue(preferences.saveOperationsProfile("https://127.0.0.1:18741", pin, hostId));
            String original = preferences.getStoredOperationsPairingRevision(hostId);
            assertNotNull(original);
            assertTrue(preferences.saveOperationsProfile("https://127.0.0.1:18742", pin, hostId));
            String replacement = preferences.getStoredOperationsPairingRevision(hostId);
            assertNotNull(replacement);
            assertNotEquals(original, replacement);

            AtomicBoolean disposed = new AtomicBoolean();
            assertEquals(AppPreferences.ProfileRemoval.STALE,
                    preferences.removeOperationsProfileIfCurrent(hostId, original, () -> disposed.set(true)));
            assertFalse(disposed.get());
            assertTrue(preferences.isActiveOperationsPairing(hostId, replacement));
            assertEquals(AppPreferences.TargetSelection.UNAVAILABLE, preferences.selectOperationsTarget(hostId, original));

            assertTrue(preferences.markOperationsProfileRevoked(hostId, replacement));
            assertEquals(AppPreferences.ProfileRemoval.REMOVED,
                    preferences.removeOperationsProfileIfCurrent(hostId, replacement, () -> disposed.set(true)));
            assertTrue(disposed.get());
            assertNull(preferences.getStoredOperationsPairingRevision(hostId));
        } finally {
            preferences.removeOperationsProfile(hostId);
        }
    }

    @Test
    public void lateConnectionFromProblemsEntryDoesNotReplaceExplicitSettings() throws Exception {
        Context target = InstrumentationRegistry.getInstrumentation().getTargetContext();
        AppPreferences preferences = new AppPreferences(target);
        assumeTrue("Use an isolated emulator with no paired computers",
                preferences.getOperationsProfileCount() == 0);
        String hostId = testHostId();
        boolean watchEnabled = preferences.isOperationsWatchUserEnabled();
        try (LoopbackHost host = new LoopbackHost(OLD_FINDING)) {
            preferences.saveOperationsWatchUserEnabled(false);
            assertTrue(preferences.saveOperationsProfile(host.endpoint(), host.pin, hostId));
            host.releaseSubsequentReports(OLD_FINDING);
            HeldConnection held = new HeldConnection(false);
            host.nextConnection.set(held);
            Intent launch = new Intent(target, OperationsActivity.class)
                    .putExtra(OperationsActivity.EXTRA_OPEN_DESTINATION, OperationsDestinationState.TRIAGE);
            try (ActivityScenario<OperationsActivity> scenario = ActivityScenario.launch(launch)) {
                boolean received = held.read.await(7L, TimeUnit.SECONDS);
                host.checkHost();
                assertTrue("Initial direct probe did not reach the pinned host", received);
                scenario.onActivity(activity -> {
                    View decor = activity.getWindow().getDecorView();
                    assertTrue(findView(decor, NavigationBarView.class).isShown());
                    selectTab(activity, "设置", "设置");
                    held.release.countDown();
                });
                assertTrue("The held server response did not finish",
                        held.written.await(7L, TimeUnit.SECONDS));

                long deadline = SystemClock.elapsedRealtime() + 750L;
                do {
                    scenario.onActivity(activity -> {
                        View decor = activity.getWindow().getDecorView();
                        assertEquals("Late connection selected a different page", "设置",
                                findView(decor, MaterialToolbar.class).getTitle().toString());
                    });
                    SystemClock.sleep(50L);
                } while (SystemClock.elapsedRealtime() < deadline);
                host.checkHost();
            }
        } finally {
            preferences.removeOperationsProfile(hostId);
            preferences.saveOperationsWatchUserEnabled(watchEnabled);
            new OperationsDeviceIdentity(hostId).delete();
        }
    }

    @Test
    public void lateDirectRevocationDoesNotInvalidateNewPairingForSameComputer() throws Exception {
        Context target = InstrumentationRegistry.getInstrumentation().getTargetContext();
        AppPreferences preferences = new AppPreferences(target);
        assumeTrue("Use an isolated emulator with no paired computers",
                preferences.getOperationsProfileCount() == 0);
        String hostId = testHostId();
        boolean watchEnabled = preferences.isOperationsWatchUserEnabled();
        try (LoopbackHost previous = new LoopbackHost(OLD_FINDING);
             LoopbackHost replacement = new LoopbackHost(CURRENT_FINDING)) {
            preferences.saveOperationsWatchUserEnabled(false);
            assertTrue(preferences.saveOperationsProfile(previous.endpoint(), previous.pin, hostId));
            String previousRevision = preferences.getOperationsPairingRevision(hostId);
            assertNotNull(previousRevision);
            previous.releaseSubsequentReports(OLD_FINDING);
            replacement.releaseSubsequentReports(CURRENT_FINDING);

            HeldConnection oldProbe = new HeldConnection(true);
            HeldConnection newProbe = new HeldConnection(false);
            previous.nextConnection.set(oldProbe);
            replacement.nextConnection.set(newProbe);
            Intent launch = new Intent(target, OperationsActivity.class)
                    .putExtra(OperationsActivity.EXTRA_OPEN_DESTINATION, OperationsDestinationState.TRIAGE);
            try (ActivityScenario<OperationsActivity> scenario = ActivityScenario.launch(launch)) {
                assertTrue("The first pairing did not reach the pinned desktop",
                        oldProbe.read.await(7L, TimeUnit.SECONDS));
                AtomicReference<OperationsActivity> activity = new AtomicReference<>();
                scenario.onActivity(current -> {
                    activity.set(current);
                    assertTrue(preferences.saveOperationsProfile(
                            replacement.endpoint(), replacement.pin, hostId));
                });
                String replacementRevision = preferences.getOperationsPairingRevision(hostId);
                assertNotNull(replacementRevision);
                assertNotEquals(previousRevision, replacementRevision);
                assertTrue("The new pairing should begin its pinned probe while the old reply is held",
                        newProbe.read.await(7L, TimeUnit.SECONDS));

                oldProbe.release.countDown();
                assertTrue("The old pinned desktop did not finish its revocation reply",
                        oldProbe.written.await(7L, TimeUnit.SECONDS));
                newProbe.release.countDown();
                assertTrue("The new pairing's Problems report did not reach the UI",
                        OperationsInstrumentedViews.awaitText(activity.get(), CURRENT_FINDING));

                scenario.onActivity(current -> {
                    View decor = current.getWindow().getDecorView();
                    assertEquals("问题中心", findView(decor, MaterialToolbar.class).getTitle().toString());
                    assertNull(findVisibleText(decor, OLD_FINDING));
                    assertTrue(preferences.isActiveOperationsPairing(hostId, replacementRevision));
                    assertEquals(replacement.endpoint(), preferences.getOperationsEndpoint());
                });
                previous.checkHost();
                replacement.checkHost();
            }
        } finally {
            preferences.removeOperationsProfile(hostId);
            preferences.saveOperationsWatchUserEnabled(watchEnabled);
            new OperationsDeviceIdentity(hostId).delete();
        }
    }

    @Test
    public void liveMonitorDropsHeldSamplesAndTrendWhenLeavingThePage() throws Exception {
        Context target = InstrumentationRegistry.getInstrumentation().getTargetContext();
        AppPreferences preferences = new AppPreferences(target);
        assumeTrue("Use an isolated emulator with no paired computers",
                preferences.getOperationsProfileCount() == 0);
        String hostId = testHostId();
        boolean watchEnabled = preferences.isOperationsWatchUserEnabled();
        try (LoopbackHost host = new LoopbackHost(OLD_FINDING)) {
            host.monitorToolAvailable = true;
            preferences.saveOperationsWatchUserEnabled(false);
            assertTrue(preferences.saveOperationsProfile(host.endpoint(), host.pin, hostId));
            Intent launch = new Intent(target, OperationsActivity.class)
                    .putExtra(OperationsActivity.EXTRA_OPEN_DESTINATION, OperationsDestinationState.TOOLS);
            try (ActivityScenario<OperationsActivity> scenario = ActivityScenario.launch(launch)) {
                AtomicReference<OperationsActivity> activity = new AtomicReference<>();
                scenario.onActivity(activity::set);
                assertTrue("Tools did not verify the desktop monitor capability",
                        OperationsInstrumentedViews.awaitTextEndingWith(
                                activity.get(), "电脑能力与运行状态已核对"));
                assertToolboxRefreshKeepsSearch(scenario, activity.get(), host);

                MonitorReply first = host.holdMonitor(25, "unresponsive");
                scenario.onActivity(current -> clickText(current, "持续观察"));
                first.awaitRead();
                first.release.countDown();
                assertTrue(OperationsInstrumentedViews.awaitText(activity.get(), "CPU 25% · 无响应"));
                scenario.onActivity(current -> {
                    View decor = current.getWindow().getDecorView();
                    assertEquals("持续观察", findView(decor, MaterialToolbar.class).getTitle().toString());
                    assertShareEnabled(decor, false);
                    clickText(current, "自动观察");
                    assertNotNull(findVisibleText(decor, "自动观察已暂停 · 当前快照保留"));
                    assertNotNull(findVisibleText(decor, "CPU 25% · 无响应"));
                });

                MonitorReply manual = host.holdMonitor(42, "responsive");
                scenario.onActivity(current -> clickText(current, "立即刷新"));
                manual.awaitRead();
                manual.release.countDown();
                assertTrue(OperationsInstrumentedViews.awaitText(activity.get(), "CPU 42% · 正常"));
                scenario.onActivity(current -> assertShareEnabled(current.getWindow().getDecorView(), true));

                MonitorReply abandoned = host.holdMonitor(91, "responsive");
                abandoned.allowDisconnect = true;
                scenario.onActivity(current -> clickText(current, "立即刷新"));
                abandoned.awaitRead();
                scenario.onActivity(current -> selectTab(current, "设置", "设置"));
                assertTrue(OperationsInstrumentedViews.awaitText(activity.get(), "设置"));

                scenario.onActivity(current -> selectTab(current, "工具", null));
                assertTrue(OperationsInstrumentedViews.awaitText(activity.get(), "运维工具"));
                abandoned.release.countDown();
                assertTrue("Previous monitor response did not finish",
                        abandoned.written.await(7L, TimeUnit.SECONDS));
                assertTrue("Tools did not resume after the abandoned monitor request",
                        OperationsInstrumentedViews.awaitTextEndingWith(
                                activity.get(), "电脑能力与运行状态已核对"));
                scenario.onActivity(current -> {
                    View decor = current.getWindow().getDecorView();
                    assertEquals("运维工具", findView(decor, MaterialToolbar.class).getTitle().toString());
                    assertNull(findVisibleText(decor, "CPU 91% · 正常"));
                    assertNull(findVisibleText(decor, "分享脱敏趋势"));
                });

                MonitorReply reopened = host.holdMonitor(33, "responsive");
                scenario.onActivity(current -> clickText(current, "持续观察"));
                reopened.awaitRead();
                reopened.release.countDown();
                assertTrue("The reopened monitor response did not finish",
                        reopened.written.await(7L, TimeUnit.SECONDS));
                host.checkHost();
                assertTrue("The reopened monitor did not render its fresh CPU sample",
                        OperationsInstrumentedViews.awaitText(activity.get(), "CPU 33% · 正常"));
                scenario.onActivity(current -> {
                    View decor = current.getWindow().getDecorView();
                    assertNull(findVisibleText(decor, "CPU 91% · 正常"));
                    assertShareEnabled(decor, false);
                });
                host.checkHost();
            }
        } finally {
            preferences.removeOperationsProfile(hostId);
            preferences.saveOperationsWatchUserEnabled(watchEnabled);
            new OperationsDeviceIdentity(hostId).delete();
        }
    }

    private static void assertShareEnabled(View decor, boolean enabled) {
        View share = findVisibleText(decor, "分享脱敏趋势");
        assertNotNull("The monitor should expose the trend sharing control", share);
        assertEquals(enabled, share.isEnabled());
    }

    @Test
    public void queuedWindowActionDoesNotWriteAfterComputerSwitch() throws Exception {
        Context target = InstrumentationRegistry.getInstrumentation().getTargetContext();
        AppPreferences preferences = new AppPreferences(target);
        assumeTrue("Use an isolated emulator with no paired computers",
                preferences.getOperationsProfileCount() == 0);
        String previousId = testHostId();
        String replacementId = testHostId();
        boolean watchEnabled = preferences.isOperationsWatchUserEnabled();
        try (LoopbackHost previous = new LoopbackHost(OLD_FINDING);
             LoopbackHost replacement = new LoopbackHost(CURRENT_FINDING)) {
            previous.monitorToolAvailable = true;
            previous.windowToolAvailable = true;
            replacement.monitorToolAvailable = true;
            previous.releaseSubsequentReports(OLD_FINDING);
            replacement.releaseSubsequentReports(CURRENT_FINDING);
            preferences.saveOperationsWatchUserEnabled(false);
            assertTrue(preferences.saveOperationsProfile(replacement.endpoint(), replacement.pin, replacementId));
            assertTrue(preferences.saveOperationsProfile(previous.endpoint(), previous.pin, previousId));
            Intent launch = new Intent(target, OperationsActivity.class)
                    .putExtra(OperationsActivity.EXTRA_OPEN_DESTINATION, OperationsDestinationState.TOOLS);
            try (ActivityScenario<OperationsActivity> scenario = ActivityScenario.launch(launch)) {
                AtomicReference<OperationsActivity> activity = new AtomicReference<>();
                scenario.onActivity(activity::set);
                assertTrue(OperationsInstrumentedViews.awaitTextEndingWith(
                        activity.get(), "电脑能力与运行状态已核对"));

                MonitorReply previousRead = previous.holdMonitor(19, "responsive");
                previousRead.allowDisconnect = true;
                scenario.onActivity(current -> clickText(current, "持续观察"));
                previousRead.awaitRead();
                scenario.onActivity(current -> clickText(current, "返回运维工具"));
                assertTrue(OperationsInstrumentedViews.awaitTextEndingWith(
                        activity.get(), "电脑能力与运行状态已核对"));
                scenario.onActivity(current -> {
                    clickText(current, "显示主窗口");
                    assertNotNull(findVisibleText(current.getWindow().getDecorView(), "正在执行安全桌面操作…"));
                    assertTrue(preferences.selectOperationsProfile(replacementId));
                });

                assertTrue(OperationsInstrumentedViews.awaitText(
                        activity.get(), preferences.getOperationsProfileLabel(replacementId)));
                assertTrue(OperationsInstrumentedViews.awaitTextEndingWith(
                        activity.get(), "电脑能力与运行状态已核对"));
                MonitorReply newRead = replacement.holdMonitor(55, "responsive");
                scenario.onActivity(current -> clickText(current, "持续观察"));
                previousRead.release.countDown();

                // The next monitor read uses the same serial worker as the queued window action.
                newRead.awaitRead();
                assertEquals("A queued command must not reach the previous computer", 0L, previous.windowShows.get());
                assertEquals("A queued command must not redirect to the new computer", 0L, replacement.windowShows.get());
                newRead.release.countDown();
                assertTrue(OperationsInstrumentedViews.awaitText(activity.get(), "CPU 55% · 正常"));
                previous.checkHost();
                replacement.checkHost();
            }
        } finally {
            preferences.removeOperationsProfile(previousId);
            preferences.removeOperationsProfile(replacementId);
            preferences.saveOperationsWatchUserEnabled(watchEnabled);
            new OperationsDeviceIdentity(previousId).delete();
            new OperationsDeviceIdentity(replacementId).delete();
        }
    }

    private static void assertToolboxRefreshKeepsSearch(
            ActivityScenario<OperationsActivity> scenario, OperationsActivity activity,
            LoopbackHost host) throws Exception {
        MonitorReply refreshReply = host.holdMonitor(15, "responsive");
        scenario.onActivity(current -> {
            EditText search = current.findViewById(R.id.operations_toolbox_search_input);
            search.setText("持续观察");
            MaterialToolbar toolbar = findView(current.getWindow().getDecorView(), MaterialToolbar.class);
            MenuItem refresh = findMenuItem(toolbar.getMenu(), "刷新工具可用性");
            assertTrue(refresh.isEnabled());
            assertTrue(toolbar.getMenu().performIdentifierAction(refresh.getItemId(), 0));
            assertFalse(refresh.isEnabled());
            assertSame(search, current.findViewById(R.id.operations_toolbox_search_input));
            assertEquals("持续观察", search.getText().toString());
        });
        refreshReply.awaitRead();
        refreshReply.release.countDown();
        assertTrue(OperationsInstrumentedViews.awaitTextEndingWith(
                activity, "电脑能力与运行状态已核对"));
        scenario.onActivity(current -> {
            EditText search = current.findViewById(R.id.operations_toolbox_search_input);
            assertEquals("持续观察", search.getText().toString());
            assertNotNull(findVisibleText(current.getWindow().getDecorView(), "搜索结果 · 1 项"));
            search.setText("");
        });
    }

    @Test
    public void returningToProblemsWhilePreviousReadIsPendingUsesNewReport() throws Exception {
        withProblemCenter(null, (scenario, host) -> {
            PendingReport previous = host.awaitReportRequest();
            previous.allowDisconnect = true;
            scenario.onActivity(activity -> selectTab(activity, "工具", "运维工具"));
            scenario.onActivity(activity -> selectTab(activity, "问题", "问题中心"));

            // A second user visit must make progress while the first desktop reply is held.
            PendingReport current = host.awaitReportRequest();
            previous.release(OLD_FINDING);
            current.release(CURRENT_FINDING);

            assertReportVisible(scenario, host, CURRENT_FINDING);
            scenario.onActivity(activity -> {
                View decor = activity.getWindow().getDecorView();
                assertEquals("问题中心", findView(decor, MaterialToolbar.class)
                        .getTitle().toString());
                assertNull(findVisibleText(decor, OLD_FINDING));
            });
        });
    }

    @Test
    public void failedRefreshKeepsPreviousReportAndInlineRetryReplacesIt() throws Exception {
        withProblemCenter(OLD_FINDING, (scenario, host) -> {
            assertReportVisible(scenario, host, OLD_FINDING);
            scenario.onActivity(activity -> {
                MaterialToolbar toolbar = findView(activity.getWindow().getDecorView(),
                        MaterialToolbar.class);
                MenuItem refresh = findMenuItem(toolbar.getMenu(), "刷新问题摘要");
                assertTrue(refresh.isEnabled());
                assertTrue(toolbar.getMenu().performIdentifierAction(refresh.getItemId(), 0));
            });

            host.awaitReportRequest().fail();
            Context target = InstrumentationRegistry.getInstrumentation().getTargetContext();
            assertReportVisible(scenario, host,
                    target.getString(R.string.operations_problem_center_refresh_failed));
            scenario.onActivity(activity -> {
                View decor = activity.getWindow().getDecorView();
                assertNotNull(findVisibleText(decor, OLD_FINDING));
                View retry = findVisibleText(decor,
                        activity.getString(R.string.operations_problem_center_retry));
                assertNotNull(retry);
                assertTrue(retry.performClick());
            });

            host.awaitReportRequest().release(CURRENT_FINDING);
            assertReportVisible(scenario, host, CURRENT_FINDING);
            scenario.onActivity(activity -> assertNull(findVisibleText(
                    activity.getWindow().getDecorView(), OLD_FINDING)));
        });
    }

    @Test
    public void externalTargetChangeClearsPreviousComputerEvidenceBeforeNewReport()
            throws Exception {
        String otherHostId = testHostId();
        try (LoopbackHost other = new LoopbackHost(null)) {
            withProblemCenter(OLD_FINDING, (scenario, host) -> {
                assertReportVisible(scenario, host, OLD_FINDING);
                host.releaseSubsequentReports(OLD_FINDING);
                AppPreferences preferences = new AppPreferences(
                        InstrumentationRegistry.getInstrumentation().getTargetContext());
                String otherLabel = preferences.getOperationsProfileLabel(otherHostId);
                AtomicBoolean previousReportCleared = new AtomicBoolean();
                CountDownLatch selectionRendered = new CountDownLatch(1);
                scenario.onActivity(activity -> {
                    assertTrue(preferences.selectOperationsProfile(otherHostId));
                    View decor = activity.getWindow().getDecorView();
                    decor.post(() -> {
                        previousReportCleared.set(findVisibleText(decor, OLD_FINDING) == null);
                        other.releaseSubsequentReports(CURRENT_FINDING);
                        selectionRendered.countDown();
                    });
                });
                assertTrue("The computer change did not reach the page",
                        selectionRendered.await(7, TimeUnit.SECONDS));
                assertTrue("The previous computer's report remained visible before the new reply",
                        previousReportCleared.get());

                assertReportVisible(scenario, other, CURRENT_FINDING);
                scenario.onActivity(activity -> {
                    MaterialToolbar toolbar = findView(activity.getWindow().getDecorView(),
                            MaterialToolbar.class);
                    assertEquals(otherLabel, toolbar.getSubtitle().toString());
                });
            }, otherHostId, other);
        }
    }

    private static void withProblemCenter(String initialReport, ProblemCenterTest test)
            throws Exception {
        withProblemCenter(initialReport, test, null, null);
    }

    private static void withProblemCenter(
            String initialReport, ProblemCenterTest test,
            String otherHostId, LoopbackHost other) throws Exception {
        Context target = InstrumentationRegistry.getInstrumentation().getTargetContext();
        AppPreferences preferences = new AppPreferences(target);
        assumeTrue("Use an isolated emulator with no paired computers",
                preferences.getOperationsProfileCount() == 0);

        String hostId = testHostId();
        boolean watchEnabled = preferences.isOperationsWatchUserEnabled();
        try (LoopbackHost host = new LoopbackHost(initialReport)) {
            preferences.saveOperationsWatchUserEnabled(false);
            if (other != null) {
                assertTrue(preferences.saveOperationsProfile(
                        other.endpoint(), other.pin, otherHostId));
            }
            assertTrue(preferences.saveOperationsProfile(host.endpoint(), host.pin, hostId));
            Intent launch = new Intent(target, OperationsActivity.class)
                    .putExtra(OperationsActivity.EXTRA_OPEN_DESTINATION,
                            OperationsDestinationState.SETTINGS);

            try (ActivityScenario<OperationsActivity> scenario = ActivityScenario.launch(launch)) {
                scenario.onActivity(activity -> selectTab(activity, "问题", null));
                test.run(scenario, host);
            }
        } finally {
            preferences.removeOperationsProfile(hostId);
            preferences.saveOperationsWatchUserEnabled(watchEnabled);
            new OperationsDeviceIdentity(hostId).delete();
            if (otherHostId != null) {
                preferences.removeOperationsProfile(otherHostId);
                new OperationsDeviceIdentity(otherHostId).delete();
            }
        }
    }

    private static String testHostId() {
        return "triage_test_" + UUID.randomUUID().toString().replace("-", "");
    }

    private static void selectTab(OperationsActivity activity, String tab, String pageTitle) {
        View decor = activity.getWindow().getDecorView();
        NavigationBarView navigation = findView(decor, NavigationBarView.class);
        assertNotNull(navigation);
        navigation.setSelectedItemId(findMenuItem(navigation.getMenu(), tab).getItemId());
        if (pageTitle != null) {
            assertEquals(pageTitle, findView(decor, MaterialToolbar.class).getTitle().toString());
        }
    }

    private static MenuItem findMenuItem(Menu menu, String title) {
        for (int index = 0; index < menu.size(); index++) {
            if (title.contentEquals(menu.getItem(index).getTitle())) {
                return menu.getItem(index);
            }
        }
        throw new AssertionError("Menu item is missing: " + title);
    }

    private static <T extends View> T findView(View view, Class<T> expectedClass) {
        if (expectedClass.isInstance(view)) {
            return expectedClass.cast(view);
        }
        if (view instanceof ViewGroup) {
            ViewGroup group = (ViewGroup) view;
            for (int index = 0; index < group.getChildCount(); index++) {
                T match = findView(group.getChildAt(index), expectedClass);
                if (match != null) {
                    return match;
                }
            }
        }
        return null;
    }

    private static void assertReportVisible(ActivityScenario<OperationsActivity> scenario,
            LoopbackHost host, String text) {
        AtomicBoolean found = new AtomicBoolean();
        long deadline = SystemClock.elapsedRealtime() + 6_000L;
        do {
            scenario.onActivity(activity -> found.set(
                    findVisibleText(activity.getWindow().getDecorView(), text) != null));
            if (found.get()) {
                return;
            }
            SystemClock.sleep(40L);
        } while (SystemClock.elapsedRealtime() < deadline);
        host.checkHost();
        List<String> visible = new ArrayList<>();
        scenario.onActivity(activity -> collectVisibleText(
                activity.getWindow().getDecorView(), visible));
        throw new AssertionError("The problems page did not show " + text
                + "; visible=" + visible + "; " + host.describeTriage());
    }

    private static void collectVisibleText(View view, List<String> values) {
        if (!view.isShown() || values.size() >= 14) {
            return;
        }
        if (view instanceof TextView && ((TextView) view).length() > 0) {
            values.add(((TextView) view).getText().toString());
        }
        if (view instanceof ViewGroup) {
            ViewGroup group = (ViewGroup) view;
            for (int index = 0; index < group.getChildCount(); index++) {
                collectVisibleText(group.getChildAt(index), values);
            }
        }
    }

    private static View findVisibleText(View view, String text) {
        if (view.getVisibility() != View.VISIBLE) {
            return null;
        }
        if (view instanceof TextView && text.contentEquals(((TextView) view).getText())) {
            return view;
        }
        if (view instanceof ViewGroup) {
            ViewGroup group = (ViewGroup) view;
            for (int index = 0; index < group.getChildCount(); index++) {
                View match = findVisibleText(group.getChildAt(index), text);
                if (match != null) {
                    return match;
                }
            }
        }
        return null;
    }

    private interface ProblemCenterTest {
        void run(ActivityScenario<OperationsActivity> scenario, LoopbackHost host) throws Exception;
    }

    private static final class PendingReport {
        final BlockingQueue<String> response = new LinkedBlockingQueue<>();
        volatile boolean allowDisconnect;

        void release(String finding) {
            response.add(finding);
        }

        void fail() {
            response.add("");
        }
    }

    private static final class HeldConnection {
        final boolean revoked;
        final CountDownLatch read = new CountDownLatch(1);
        final CountDownLatch release = new CountDownLatch(1);
        final CountDownLatch written = new CountDownLatch(1);

        HeldConnection(boolean revoked) {
            this.revoked = revoked;
        }
    }

    private static final class MonitorReply {
        final JSONObject snapshot;
        final CountDownLatch read = new CountDownLatch(1);
        final CountDownLatch release = new CountDownLatch(1);
        final CountDownLatch written = new CountDownLatch(1);
        boolean allowDisconnect;

        MonitorReply(JSONObject snapshot) {
            this.snapshot = snapshot;
        }

        void awaitRead() throws InterruptedException {
            assertTrue("No signed monitor GET reached the loopback computer",
                    read.await(7L, TimeUnit.SECONDS));
        }
    }

    private static final class LoopbackHost implements AutoCloseable {
        final String pin;
        volatile boolean monitorToolAvailable;
        volatile boolean windowToolAvailable;
        final AtomicLong windowShows = new AtomicLong();
        private final SSLServerSocket socket;
        private final ExecutorService workers = Executors.newCachedThreadPool();
        private final BlockingQueue<PendingReport> requests = new LinkedBlockingQueue<>();
        private final BlockingQueue<MonitorReply> monitorReplies = new LinkedBlockingQueue<>();
        private final AtomicReference<Exception> failure = new AtomicReference<>();
        private final AtomicReference<String> initialReport;
        private final AtomicReference<String> subsequentReport = new AtomicReference<>();
        final AtomicReference<HeldConnection> nextConnection = new AtomicReference<>();
        private final AtomicLong lastTriageRead = new AtomicLong();
        private final AtomicLong lastTriageReply = new AtomicLong();

        LoopbackHost(String initialReport) throws Exception {
            this.initialReport = new AtomicReference<>(initialReport);
            // Test-only TLS material. The production client checks this leaf pin normally.
            char[] password = "operations-test".toCharArray();
            Context testContext = InstrumentationRegistry.getInstrumentation().getContext();
            KeyStore keys = KeyStore.getInstance("PKCS12");
            try (InputStream input = testContext.getAssets().open("operations-test-loopback.p12")) {
                keys.load(input, password);
            }
            byte[] digest = MessageDigest.getInstance("SHA-256").digest(
                    keys.getCertificate("operations-loopback").getEncoded());
            StringBuilder hex = new StringBuilder();
            for (byte value : digest) {
                hex.append(String.format(Locale.ROOT, "%02x", value & 0xff));
            }
            pin = hex.toString();

            KeyManagerFactory keyManager = KeyManagerFactory.getInstance(
                    KeyManagerFactory.getDefaultAlgorithm());
            keyManager.init(keys, password);
            SSLContext ssl = SSLContext.getInstance("TLS");
            ssl.init(keyManager.getKeyManagers(), null, null);
            socket = (SSLServerSocket) ssl.getServerSocketFactory().createServerSocket(
                    0, 8, InetAddress.getByName("127.0.0.1"));
            workers.execute(this::accept);
        }

        String endpoint() {
            return "https://127.0.0.1:" + socket.getLocalPort();
        }

        PendingReport awaitReportRequest() throws InterruptedException {
            PendingReport request = requests.poll(7, TimeUnit.SECONDS);
            checkHost();
            assertNotNull("No direct GET /ops/v1/triage reached the loopback desktop", request);
            return request;
        }

        MonitorReply holdMonitor(int cpuPercent, String uiState) throws Exception {
            JSONObject snapshot = new JSONObject()
                    .put("flow", new JSONObject().put("available", true).put("isActive", true)
                            .put("phase", "running").put("cancelAvailable", false))
                    .put("performance", new JSONObject().put("cpuPercent", cpuPercent)
                            .put("workingSetMb", 987)
                            .put("mainUi", new JSONObject().put("state", uiState)))
                    .put("alerts", new JSONObject().put("warningCount", 1).put("primarySource", "flow"));
            MonitorReply reply = new MonitorReply(snapshot);
            monitorReplies.add(reply);
            return reply;
        }

        void releaseSubsequentReports(String finding) {
            subsequentReport.set(finding);
            for (PendingReport request : requests) {
                request.allowDisconnect = true;
                request.response.offer(finding);
            }
        }

        void checkHost() {
            Exception error = failure.get();
            if (error != null) {
                throw new AssertionError("The loopback desktop failed", error);
            }
        }

        String describeTriage() {
            return "last triage read elapsed-ms=" + lastTriageRead.get()
                    + ", reply elapsed-ms=" + lastTriageReply.get();
        }

        private void accept() {
            try {
                while (!socket.isClosed()) {
                    Socket connection = socket.accept();
                    workers.execute(() -> reply(connection));
                }
            } catch (Exception error) {
                if (!socket.isClosed()) {
                    failure.compareAndSet(null, error);
                }
            }
        }

        private void reply(Socket connection) {
            PendingReport report = null;
            HeldConnection held = null;
            MonitorReply monitor = null;
            try (Socket client = connection;
                 BufferedReader input = new BufferedReader(new InputStreamReader(
                         client.getInputStream(), StandardCharsets.US_ASCII))) {
                client.setSoTimeout(5_000);
                String requestLine = input.readLine();
                boolean signed = false;
                String line;
                while ((line = input.readLine()) != null && !line.isEmpty()) {
                    signed |= line.toLowerCase(Locale.ROOT).startsWith("x-cv-signature: ");
                }
                if (!signed || requestLine == null) {
                    throw new IOException("Expected an authenticated desktop GET");
                }
                String status = "200 OK";
                JSONObject response = new JSONObject();
                JSONObject data = new JSONObject();
                boolean triage = requestLine.startsWith("GET /ops/v1/triage ");
                if (triage) {
                    lastTriageRead.set(SystemClock.elapsedRealtime());
                    String finding = initialReport.getAndSet(null);
                    if (finding == null) {
                        report = new PendingReport();
                        requests.add(report);
                        finding = subsequentReport.get();
                        if (finding == null) {
                            finding = report.response.poll(30, TimeUnit.SECONDS);
                        } else {
                            report.allowDisconnect = true;
                        }
                    }
                    if (finding == null) {
                        return;
                    }
                    if (finding.isEmpty()) {
                        status = "503 Service Unavailable";
                    } else {
                        data.put("findings", new JSONArray().put(new JSONObject()
                                .put("severity", "warning").put("category", "events")
                                .put("title", finding)));
                    }
                } else if (requestLine.startsWith("GET /ops/v1/capabilities ")) {
                    JSONArray capabilities = new JSONArray();
                    if (monitorToolAvailable) {
                        capabilities.put(new JSONObject().put("id", "ops.monitor.read")
                                .put("available", true)
                                .put("discoverableOn", new JSONArray().put("android")));
                    }
                    if (windowToolAvailable) {
                        capabilities.put(new JSONObject().put("id", "ops.window.show")
                                .put("available", true)
                                .put("discoverableOn", new JSONArray().put("android")));
                    }
                    data.put("capabilities", capabilities);
                } else if (requestLine.startsWith("POST /ops/v1/actions/window/show ")) {
                    windowShows.incrementAndGet();
                    data.put("message", "Test desktop window action");
                } else if (requestLine.startsWith("GET /ops/v1/monitor ")) {
                    monitor = monitorReplies.poll();
                    if (monitor != null) {
                        monitor.read.countDown();
                        if (!monitor.release.await(12L, TimeUnit.SECONDS)) {
                            throw new IOException("Monitor response was never released");
                        }
                        data = monitor.snapshot;
                    }
                } else if (requestLine.startsWith("GET /ops/v1/snapshot ")) {
                    held = nextConnection.getAndSet(null);
                    if (held != null) {
                        held.read.countDown();
                        if (!held.release.await(12L, TimeUnit.SECONDS)) {
                            throw new IOException("Initial connection response was never released");
                        }
                        if (held.revoked) {
                            status = "401 Unauthorized";
                            response.put("error", new JSONObject()
                                    .put("code", "unknown_or_revoked_device"));
                        }
                    }
                }
                if (!response.has("error")) {
                    response.put("data", data);
                }
                byte[] body = response.toString().getBytes(StandardCharsets.UTF_8);
                OutputStream output = client.getOutputStream();
                output.write(("HTTP/1.1 " + status + "\r\nContent-Type: application/json\r\n"
                        + "Connection: close\r\nContent-Length: " + body.length + "\r\n\r\n")
                        .getBytes(StandardCharsets.US_ASCII));
                output.write(body);
                output.flush();
                if (triage) {
                    lastTriageReply.set(SystemClock.elapsedRealtime());
                }
            } catch (InterruptedException closed) {
                Thread.currentThread().interrupt();
            } catch (Exception error) {
                if (!socket.isClosed()
                        && !(error instanceof IOException && report != null
                        && report.allowDisconnect)
                        && !(error instanceof IOException && monitor != null
                        && monitor.allowDisconnect && monitor.release.getCount() == 0L)
                        && !(error instanceof IOException && held != null
                        && held.release.getCount() == 0L)) {
                    failure.compareAndSet(null, error);
                }
            } finally {
                if (held != null) {
                    held.written.countDown();
                }
                if (monitor != null) {
                    monitor.written.countDown();
                }
            }
        }

        @Override
        public void close() throws IOException {
            socket.close();
            workers.shutdownNow();
        }
    }
}
