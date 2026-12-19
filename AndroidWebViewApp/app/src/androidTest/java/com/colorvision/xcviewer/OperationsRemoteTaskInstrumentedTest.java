package com.colorvision.xcviewer;

import android.app.Instrumentation;
import android.content.Context;
import android.content.Intent;
import android.os.SystemClock;
import android.security.keystore.KeyGenParameterSpec;
import android.security.keystore.KeyProperties;
import android.util.Base64;
import android.view.Menu;
import android.view.View;
import android.view.ViewGroup;

import androidx.test.core.app.ActivityScenario;
import androidx.test.ext.junit.runners.AndroidJUnit4;
import androidx.test.platform.app.InstrumentationRegistry;
import androidx.test.runner.lifecycle.ActivityLifecycleCallback;
import androidx.test.runner.lifecycle.ActivityLifecycleMonitor;
import androidx.test.runner.lifecycle.ActivityLifecycleMonitorRegistry;
import androidx.test.runner.lifecycle.Stage;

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
import java.net.Proxy;
import java.net.ProxySelector;
import java.net.ServerSocket;
import java.net.Socket;
import java.net.SocketAddress;
import java.net.SocketException;
import java.net.URI;
import java.nio.charset.StandardCharsets;
import java.security.KeyPairGenerator;
import java.security.KeyStore;
import java.security.MessageDigest;
import java.security.PrivateKey;
import java.security.Signature;
import java.util.Collections;
import java.util.Date;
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
import java.util.concurrent.atomic.AtomicReference;

import javax.net.ssl.KeyManagerFactory;
import javax.net.ssl.SSLContext;
import javax.net.ssl.SSLServerSocket;
import javax.security.auth.x500.X500Principal;

import static com.colorvision.xcviewer.OperationsInstrumentedViews.clickText;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;
import static org.junit.Assume.assumeTrue;

@RunWith(AndroidJUnit4.class)
public final class OperationsRemoteTaskInstrumentedTest {
    private static final String TASK_ID = "instrumented_recent_task";
    private static final String IDEMPOTENCY_KEY = "instrumented_unique_request";
    private static final String CAPABILITY = OperationsRelayPolicy.CAPABILITY_SHOW_WINDOW;
    private static final String DIAGNOSTICS = OperationsRelayPolicy.CAPABILITY_REQUEST_DIAGNOSTICS;
    private static final String DIAGNOSTIC_HOST = "instrumented_diag_fixture";
    private static final String RELAY_PATH = "/api/ops/v1/device-relay/";
    private static final String LOCAL_DIAGNOSTIC_PATH = "/ops/v1/jobs/relay-diagnostics/" + TASK_ID;
    private static final String RECENT_REQUEST = "最近远程请求";
    private static final String QUERY_RECEIPT = "查询回执";
    private static final String NO_SIGNED_RECEIPT = "尚无电脑签名回执";
    private static final String WINDOW_SHOWN = "电脑主窗口已显示";

    @Test
    public void relayPreferenceUsesDirectWhenSignedRelaySnapshotIsStale() throws Exception {
        Context target = InstrumentationRegistry.getInstrumentation().getTargetContext();
        AppPreferences preferences = new AppPreferences(target);
        assumeTrue("Use an isolated emulator with no paired computers",
                preferences.getOperationsProfileCount() == 0);
        String hostId = DIAGNOSTIC_HOST;
        boolean watchEnabled = preferences.isOperationsWatchUserEnabled();
        try (RelayFixture relay = new RelayFixture(hostId, CAPABILITY, false, DirectFixture.OVERVIEW)) {
            relay.snapshotReply = SnapshotReply.STALE;
            preferences.saveOperationsWatchUserEnabled(false);
            assertTrue(preferences.saveOperationsProfile(
                    relay.directEndpoint(), relay.certificatePin, hostId));
            preferences.saveOperationsConnectionPreference(OperationsConnectionPreference.RELAY);
            try (ActivityScenario<OperationsActivity> scenario =
                         ActivityScenario.launch(OperationsActivity.class)) {
                assertTrue("The preferred signed relay was not probed",
                        relay.relaySnapshotRead.await(7L, TimeUnit.SECONDS));
                assertTrue("Stale signed relay should fall back to direct",
                        relay.directSnapshotRead.await(7L, TimeUnit.SECONDS));
                String direct = OperationsDashboardOverview.directConnectionState(true)
                        + "\n" + OperationsDashboardOverview.monitoringSummary(false, false);
                assertTrue("Direct should own the page while that signed relay snapshot is stale",
                        awaitText(scenario, direct));
                assertEquals(OperationsConnectionPreference.RELAY,
                        preferences.getOperationsConnectionPreference());
                relay.checkFailure();
            }
        } finally {
            preferences.removeOperationsProfile(hostId);
            preferences.saveOperationsWatchUserEnabled(watchEnabled);
            new OperationsDeviceIdentity(hostId).delete();
        }
    }

    @Test
    public void launcherToolsRecoversAfterRecreationWithoutLosingPairing() throws Exception {
        Instrumentation instrumentation = InstrumentationRegistry.getInstrumentation();
        Context target = instrumentation.getTargetContext();
        AppPreferences preferences = new AppPreferences(target);
        assumeTrue("Use an isolated emulator with no paired computers",
                preferences.getOperationsProfileCount() == 0);
        String hostId = "relay_test_" + UUID.randomUUID().toString().replace("-", "");
        boolean watchEnabled = preferences.isOperationsWatchUserEnabled();
        try (RelayFixture relay = new RelayFixture(hostId, CAPABILITY, false, DirectFixture.NONE)) {
            relay.snapshotReply = SnapshotReply.UNAUTHORIZED;
            preferences.saveOperationsWatchUserEnabled(false);
            assertTrue(preferences.saveOperationsProfile(
                    "https://127.0.0.1:1", relay.certificatePin, hostId));
            preferences.saveOperationsConnectionPreference(OperationsConnectionPreference.RELAY);

            ActivityLifecycleMonitor lifecycle = ActivityLifecycleMonitorRegistry.getInstance();
            BlockingQueue<OperationsActivity> resumes = new LinkedBlockingQueue<>();
            AtomicReference<OperationsActivity> lastResumed = new AtomicReference<>();
            ActivityLifecycleCallback listener = (activity, stage) -> {
                if (stage == Stage.RESUMED && activity instanceof OperationsActivity) {
                    OperationsActivity operations = (OperationsActivity) activity;
                    if (operations != lastResumed.getAndSet(operations)) {
                        resumes.add(operations);
                    }
                }
            };
            instrumentation.runOnMainSync(() -> lifecycle.addLifecycleCallback(listener));
            try {
                target.startActivity(new Intent(target, MainActivity.class)
                        .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
                        .putExtra(MainActivity.EXTRA_START_TAB, MainActivity.TAB_TOOLS));
                OperationsActivity original = resumes.poll(7L, TimeUnit.SECONDS);
                assertNotNull("The launcher did not open the paired workspace", original);
                assertTrue("The relay did not receive the device-authorized snapshot request",
                        relay.relaySnapshotRead.await(7L, TimeUnit.SECONDS));
                assertTrue("Relay authorization loss should offer connection recovery",
                        OperationsInstrumentedViews.awaitText(original, "连接恢复"));
                assertTrue("The paired computer was lost after an untrusted relay error",
                        preferences.hasOperationsProfile());
                assertEquals(hostId, preferences.getOperationsHostId());

                instrumentation.runOnMainSync(original::recreate);
                OperationsActivity restored = resumes.poll(7L, TimeUnit.SECONDS);
                assertNotNull("The workspace did not resume after Activity recreation", restored);
                assertTrue("The recovery page should remain available after recreation",
                        OperationsInstrumentedViews.awaitText(restored, "连接恢复"));
                relay.snapshotReply = SnapshotReply.FRESH;
                instrumentation.runOnMainSync(() -> clickText(restored, "立即重试"));
                assertTrue("Retry should show the newly verified remote capability in Tools",
                        OperationsInstrumentedViews.awaitText(restored,
                                "显示或还原当前电脑的 ColorVision 主窗口"));
                instrumentation.runOnMainSync(() -> assertTitle(restored, "运维工具"));
                assertTrue(preferences.hasOperationsProfile());
                assertEquals(hostId, preferences.getOperationsHostId());
                relay.checkFailure();
            } finally {
                instrumentation.runOnMainSync(() -> {
                    lifecycle.removeLifecycleCallback(listener);
                    OperationsActivity operations = lastResumed.get();
                    if (operations != null) {
                        operations.finish();
                    }
                });
            }
        } finally {
            preferences.removeOperationsProfile(hostId);
            preferences.saveOperationsWatchUserEnabled(watchEnabled);
            new OperationsDeviceIdentity(hostId).delete();
        }
    }

    @Test
    public void recentRequestCanBeReopenedWithoutLateReceiptChangingOtherPage() throws Exception {
        Context target = InstrumentationRegistry.getInstrumentation().getTargetContext();
        AppPreferences preferences = new AppPreferences(target);
        assumeTrue("Use an isolated emulator with no paired computers",
                preferences.getOperationsProfileCount() == 0);
        String hostId = "relay_test_" + UUID.randomUUID().toString().replace("-", "");
        boolean watchEnabled = preferences.isOperationsWatchUserEnabled();
        try (RelayFixture relay = new RelayFixture(hostId, CAPABILITY, false, DirectFixture.NONE)) {
            preferences.saveOperationsWatchUserEnabled(false);
            assertTrue(preferences.saveOperationsProfile(
                    "https://127.0.0.1:1", relay.certificatePin, hostId));
            preferences.saveOperationsConnectionPreference(OperationsConnectionPreference.RELAY);
            assertTrue(preferences.saveOperationsRelayTask(
                    hostId, preferences.getOperationsPairingRevision(hostId),
                    TASK_ID, CAPABILITY, IDEMPOTENCY_KEY, System.currentTimeMillis()));

            try (ActivityScenario<OperationsActivity> scenario = launchTools(target)) {
                assertTrue("The saved relay task did not appear in Tools",
                        awaitText(scenario, RECENT_REQUEST));
                scenario.onActivity(activity -> {
                    clickText(activity, RECENT_REQUEST);
                    assertTitle(activity, RECENT_REQUEST);
                });

                relay.nextReceipt().finish("queued");
                assertTrue("A relay's unsigned completion must leave the request unconfirmed",
                        awaitText(scenario, NO_SIGNED_RECEIPT));
                PendingReceipt abandoned = relay.nextReceipt();
                scenario.onActivity(activity -> {
                    selectTab(activity, "设置");
                    assertTitle(activity, "设置");
                });
                abandoned.finish("completed");
                assertTrue(abandoned.finished.await(4L, TimeUnit.SECONDS));
                long settling = SystemClock.elapsedRealtime() + 600L;
                do {
                    scenario.onActivity(activity -> {
                        assertTitle(activity, "设置");
                        assertFalse(hasText(activity, WINDOW_SHOWN));
                    });
                    SystemClock.sleep(60L);
                } while (SystemClock.elapsedRealtime() < settling);

                scenario.onActivity(activity -> selectTab(activity, "工具"));
                assertTrue(awaitText(scenario, RECENT_REQUEST));
                scenario.onActivity(activity -> {
                    clickText(activity, RECENT_REQUEST);
                    assertTitle(activity, RECENT_REQUEST);
                });
                relay.nextReceipt().finish("accepted");
                assertTrue("Reopening the task did not read the signed acceptance",
                        awaitText(scenario, "电脑已受理请求"));
                scenario.onActivity(activity -> clickText(activity, QUERY_RECEIPT));
                PendingReceipt manual = relay.nextReceipt();
                manual.finish("completed");
                assertTrue("The fixture did not return the manual receipt",
                        manual.finished.await(4L, TimeUnit.SECONDS));
                relay.checkFailure();
                assertTrue("The verified desktop receipt did not update the reopened request",
                        awaitText(scenario, WINDOW_SHOWN));
                relay.checkFailure();
            }
        } finally {
            preferences.removeOperationsProfile(hostId);
            preferences.saveOperationsWatchUserEnabled(watchEnabled);
            new OperationsDeviceIdentity(hostId).delete();
        }
    }

    @Test
    public void acknowledgedSubmissionStaysWithOriginalComputerAfterLeavingPage() throws Exception {
        Context target = InstrumentationRegistry.getInstrumentation().getTargetContext();
        AppPreferences preferences = new AppPreferences(target);
        assumeTrue("Use an isolated emulator with no paired computers",
                preferences.getOperationsProfileCount() == 0);
        String hostId = "relay_test_" + UUID.randomUUID().toString().replace("-", "");
        String otherHostId = "relay_other_" + UUID.randomUUID().toString().replace("-", "");
        boolean watchEnabled = preferences.isOperationsWatchUserEnabled();
        try (RelayFixture relay = new RelayFixture(hostId, CAPABILITY, true, DirectFixture.NONE)) {
            preferences.saveOperationsWatchUserEnabled(false);
            assertTrue(preferences.saveOperationsProfile(
                    "https://127.0.0.1:1", relay.certificatePin, otherHostId));
            assertTrue(preferences.saveOperationsProfile(
                    "https://127.0.0.1:1", relay.certificatePin, hostId));
            preferences.saveOperationsConnectionPreference(OperationsConnectionPreference.RELAY);

            try (ActivityScenario<OperationsActivity> scenario = launchTools(target)) {
                assertTrue("Signed relay capabilities did not enable window control",
                        awaitText(scenario, "显示或还原当前电脑的 ColorVision 主窗口"));
                scenario.onActivity(activity -> {
                    clickText(activity, "显示主窗口");
                    assertTitle(activity, "远程请求");
                });
                PendingSubmission submitted = relay.nextSubmission();
                scenario.onActivity(activity -> {
                    selectTab(activity, "设置");
                    assertTitle(activity, "设置");
                });
                assertTrue(preferences.selectOperationsProfile(otherHostId));
                submitted.acknowledge.countDown();

                long deadline = SystemClock.elapsedRealtime() + 5_000L;
                OperationsProfileRegistry.RelayTask saved = preferences.getOperationsRelayTask(hostId);
                while (saved == null && SystemClock.elapsedRealtime() < deadline) {
                    relay.checkFailure();
                    SystemClock.sleep(50L);
                    saved = preferences.getOperationsRelayTask(hostId);
                }
                assertNotNull("The submission to the original computer was not saved", saved);
                assertEquals(TASK_ID, saved.taskId);
                assertEquals(submitted.idempotencyKey, saved.idempotencyKey);
                assertEquals(otherHostId, preferences.getOperationsHostId());
                assertNull(preferences.getOperationsRelayTask(otherHostId));
                scenario.onActivity(activity -> assertTitle(activity, "设置"));
                relay.checkFailure();
            }
        } finally {
            preferences.removeOperationsProfile(hostId);
            preferences.removeOperationsProfile(otherHostId);
            preferences.saveOperationsWatchUserEnabled(watchEnabled);
            new OperationsDeviceIdentity(hostId).delete();
            new OperationsDeviceIdentity(otherHostId).delete();
        }
    }

    @Test
    public void diagnosticRequestCanReadSignedResultAfterLocalConsent() throws Exception {
        Context target = InstrumentationRegistry.getInstrumentation().getTargetContext();
        AppPreferences preferences = new AppPreferences(target);
        assumeTrue("Use an isolated emulator with no paired computers",
                preferences.getOperationsProfileCount() == 0);
        String hostId = DIAGNOSTIC_HOST;
        boolean watchEnabled = preferences.isOperationsWatchUserEnabled();
        try (RelayFixture relay = new RelayFixture(
                hostId, DIAGNOSTICS, false, DirectFixture.DIAGNOSTIC)) {
            preferences.saveOperationsWatchUserEnabled(false);
            assertTrue(preferences.saveOperationsProfile(
                    relay.directEndpoint(), relay.certificatePin, hostId));
            preferences.saveOperationsConnectionPreference(OperationsConnectionPreference.RELAY);
            assertTrue(preferences.saveOperationsRelayTask(
                    hostId, preferences.getOperationsPairingRevision(hostId),
                    TASK_ID, DIAGNOSTICS, IDEMPOTENCY_KEY, System.currentTimeMillis()));

            try (ActivityScenario<OperationsActivity> scenario = launchTools(target)) {
                assertTrue("The saved diagnostic request did not appear in Tools",
                        awaitText(scenario, RECENT_REQUEST));
                scenario.onActivity(activity -> {
                    clickText(activity, RECENT_REQUEST);
                    assertTitle(activity, RECENT_REQUEST);
                });
                relay.nextReceipt().finish("awaiting_local_consent");
                assertTrue("The signed review did not show that the computer must confirm",
                        awaitText(scenario, "等待电脑本机确认"));

                scenario.onActivity(activity -> clickText(activity, QUERY_RECEIPT));
                relay.nextReceipt().finish("completed");
                assertTrue("The same request did not show the signed diagnostic result",
                        awaitText(scenario, "诊断包已生成"));
                scenario.onActivity(activity -> {
                    assertTitle(activity, RECENT_REQUEST);
                    assertTrue("The receipt did not offer the exact direct job entry",
                            hasText(activity, "查看现场作业"));
                    assertFalse("A relay receipt alone must not expose the ZIP action",
                            hasText(activity, "下载并分享安全诊断包"));
                    clickText(activity, "查看现场作业");
                });
                boolean directRead = relay.directJobRead.await(7L, TimeUnit.SECONDS);
                relay.checkFailure();
                assertTrue("The app did not read this exact diagnostic task through pinned HTTPS",
                        directRead);
                assertTrue("Only the validated local job should offer the ZIP action",
                        awaitText(scenario, "下载并分享安全诊断包"));
                OperationsProfileRegistry.RelayTask saved = preferences.getOperationsRelayTask(hostId);
                assertNotNull(saved);
                assertEquals(TASK_ID, saved.taskId);
                assertEquals(IDEMPOTENCY_KEY, saved.idempotencyKey);
                relay.checkFailure();
            }
        } finally {
            preferences.removeOperationsProfile(hostId);
            preferences.saveOperationsWatchUserEnabled(watchEnabled);
            new OperationsDeviceIdentity(hostId).delete();
        }
    }

    private static ActivityScenario<OperationsActivity> launchTools(Context context) {
        return ActivityScenario.launch(new Intent(context, OperationsActivity.class)
                .putExtra(OperationsActivity.EXTRA_OPEN_DESTINATION, OperationsDestinationState.TOOLS));
    }

    private static void selectTab(OperationsActivity activity, String title) {
        NavigationBarView navigation = findView(
                activity.getWindow().getDecorView(), NavigationBarView.class);
        assertNotNull(navigation);
        Menu menu = navigation.getMenu();
        for (int index = 0; index < menu.size(); index++) {
            if (title.contentEquals(menu.getItem(index).getTitle())) {
                navigation.setSelectedItemId(menu.getItem(index).getItemId());
                return;
            }
        }
        throw new AssertionError("Missing navigation item " + title);
    }

    private static void assertTitle(OperationsActivity activity, String title) {
        MaterialToolbar toolbar = findView(
                activity.getWindow().getDecorView(), MaterialToolbar.class);
        assertNotNull(toolbar);
        assertEquals(title, toolbar.getTitle().toString());
    }

    private static boolean awaitText(ActivityScenario<OperationsActivity> scenario, String text) {
        AtomicBoolean found = new AtomicBoolean();
        long deadline = SystemClock.elapsedRealtime() + 6_000L;
        do {
            scenario.onActivity(activity -> found.set(hasText(activity, text)));
            if (found.get()) {
                return true;
            }
            SystemClock.sleep(50L);
        } while (SystemClock.elapsedRealtime() < deadline);
        return false;
    }

    private static boolean hasText(OperationsActivity activity, String text) {
        return OperationsInstrumentedViews.findText(activity.getWindow().getDecorView(), text) != null;
    }

    private static <T extends View> T findView(View view, Class<T> type) {
        if (type.isInstance(view)) {
            return type.cast(view);
        }
        if (view instanceof ViewGroup) {
            ViewGroup group = (ViewGroup) view;
            for (int index = 0; index < group.getChildCount(); index++) {
                T match = findView(group.getChildAt(index), type);
                if (match != null) {
                    return match;
                }
            }
        }
        return null;
    }

    private static final class PendingReceipt {
        final BlockingQueue<String> statuses = new LinkedBlockingQueue<>(1);
        final CountDownLatch finished = new CountDownLatch(1);

        void finish(String status) {
            assertTrue("Receipt already released", statuses.offer(status));
        }
    }

    private static final class PendingSubmission {
        final String idempotencyKey;
        final CountDownLatch acknowledge = new CountDownLatch(1);

        PendingSubmission(String idempotencyKey) {
            this.idempotencyKey = idempotencyKey;
        }
    }

    private enum DirectFixture {
        NONE,
        DIAGNOSTIC,
        OVERVIEW
    }

    private enum SnapshotReply {
        FRESH,
        STALE,
        UNAUTHORIZED
    }

    private static final class RelayFixture implements AutoCloseable {
        private final String hostId;
        private final String capability;
        private final boolean allowSubmission;
        private final DirectFixture directFixture;
        private final String certificateAlias;
        private final KeyStore keyStore;
        private final PrivateKey signingKey;
        private final String certificateDer;
        final String certificatePin;
        private final ServerSocket listener;
        private final SSLServerSocket directListener;
        final CountDownLatch directJobRead = new CountDownLatch(1);
        final CountDownLatch directSnapshotRead = new CountDownLatch(1);
        final CountDownLatch relaySnapshotRead = new CountDownLatch(1);
        volatile SnapshotReply snapshotReply = SnapshotReply.FRESH;
        private final ExecutorService requests = Executors.newCachedThreadPool();
        private final BlockingQueue<PendingReceipt> pendingReceipts = new LinkedBlockingQueue<>();
        private final BlockingQueue<PendingSubmission> submissions = new LinkedBlockingQueue<>();
        private final AtomicReference<String> taskIdempotency = new AtomicReference<>(IDEMPOTENCY_KEY);
        private final AtomicReference<Exception> failure = new AtomicReference<>();
        private final ProxySelector previousProxy;

        RelayFixture(String hostId, String capability, boolean allowSubmission,
                DirectFixture directFixture) throws Exception {
            this.hostId = hostId;
            this.capability = capability;
            this.allowSubmission = allowSubmission;
            this.directFixture = directFixture;
            char[] fixturePassword = "operations-test".toCharArray();
            if (directFixture != DirectFixture.NONE) {
                certificateAlias = "operations-diagnostics-loopback";
                keyStore = KeyStore.getInstance("PKCS12");
                // Conscrypt needs an exportable synthetic server key for this loopback fixture.
                try (InputStream input = InstrumentationRegistry.getInstrumentation().getContext()
                        .getAssets().open("operations-diagnostics-loopback.p12")) {
                    keyStore.load(input, fixturePassword);
                }
                signingKey = (PrivateKey) keyStore.getKey(certificateAlias, fixturePassword);
            } else {
                certificateAlias = "test_signed_relay_" + hostId;
                keyStore = KeyStore.getInstance("AndroidKeyStore");
                keyStore.load(null);
                long now = System.currentTimeMillis();
                KeyPairGenerator generator = KeyPairGenerator.getInstance("RSA", "AndroidKeyStore");
                generator.initialize(new KeyGenParameterSpec.Builder(
                        certificateAlias, KeyProperties.PURPOSE_SIGN | KeyProperties.PURPOSE_VERIFY)
                        .setKeySize(3072)
                        .setDigests(KeyProperties.DIGEST_SHA256)
                        .setSignaturePaddings(KeyProperties.SIGNATURE_PADDING_RSA_PKCS1)
                        .setCertificateSubject(
                                new X500Principal("CN=ColorVision Operations " + hostId))
                        .setCertificateNotBefore(new Date(now - 60_000L))
                        .setCertificateNotAfter(new Date(now + 600_000L))
                        .build());
                signingKey = generator.generateKeyPair().getPrivate();
            }
            byte[] der = keyStore.getCertificate(certificateAlias).getEncoded();
            certificateDer = Base64.encodeToString(der, Base64.NO_WRAP);
            StringBuilder pin = new StringBuilder();
            for (byte value : MessageDigest.getInstance("SHA-256").digest(der)) {
                pin.append(String.format(Locale.ROOT, "%02x", value & 0xff));
            }
            certificatePin = pin.toString();
            listener = new ServerSocket(0, 8, InetAddress.getByName("127.0.0.1"));
            if (directFixture != DirectFixture.NONE) {
                KeyManagerFactory manager = KeyManagerFactory.getInstance(
                        KeyManagerFactory.getDefaultAlgorithm());
                manager.init(keyStore, fixturePassword);
                SSLContext tls = SSLContext.getInstance("TLS");
                tls.init(manager.getKeyManagers(), null, null);
                directListener = (SSLServerSocket) tls.getServerSocketFactory().createServerSocket(
                        0, 8, InetAddress.getByName("127.0.0.1"));
                requests.execute(this::acceptDirect);
            } else {
                directListener = null;
            }
            requests.execute(this::accept);
            Proxy localProxy = new Proxy(Proxy.Type.HTTP, listener.getLocalSocketAddress());
            previousProxy = ProxySelector.getDefault();
            // A single local proxy intercepts all HTTP requests in the test process. It never forwards.
            ProxySelector.setDefault(new ProxySelector() {
                @Override
                public List<Proxy> select(URI uri) {
                    if (directListener != null && "https".equals(uri.getScheme())
                            && "127.0.0.1".equals(uri.getHost())
                            && uri.getPort() == directListener.getLocalPort()
                            && (directFixture == DirectFixture.OVERVIEW
                            || LOCAL_DIAGNOSTIC_PATH.equals(uri.getPath()))) {
                        return Collections.singletonList(Proxy.NO_PROXY);
                    }
                    return Collections.singletonList(localProxy);
                }

                @Override
                public void connectFailed(URI uri, SocketAddress address, IOException exception) {
                }
            });
        }

        String directEndpoint() {
            return "https://127.0.0.1:" + directListener.getLocalPort();
        }

        PendingReceipt nextReceipt() throws InterruptedException {
            PendingReceipt pending = pendingReceipts.poll(7L, TimeUnit.SECONDS);
            checkFailure();
            assertNotNull("The app did not query the known task at the fixed relay origin", pending);
            return pending;
        }

        PendingSubmission nextSubmission() throws InterruptedException {
            PendingSubmission submitted = submissions.poll(7L, TimeUnit.SECONDS);
            checkFailure();
            assertNotNull("The app did not submit the requested fake action", submitted);
            return submitted;
        }

        void checkFailure() {
            Exception cause = failure.get();
            if (cause != null) {
                throw new AssertionError("Local relay fixture failed", cause);
            }
        }

        private void accept() {
            try {
                while (!listener.isClosed()) {
                    Socket socket = listener.accept();
                    requests.execute(() -> respond(socket));
                }
            } catch (IOException closed) {
                if (!listener.isClosed()) {
                    failure.compareAndSet(null, closed);
                }
            }
        }

        private void acceptDirect() {
            try {
                while (!directListener.isClosed()) {
                    Socket connection = directListener.accept();
                    requests.execute(() -> respondDirect(connection));
                }
            } catch (IOException closed) {
                if (!directListener.isClosed()) {
                    failure.compareAndSet(null, closed);
                }
            }
        }

        private void respondDirect(Socket socket) {
            try (Socket connection = socket;
                 BufferedReader input = new BufferedReader(new InputStreamReader(
                         connection.getInputStream(), StandardCharsets.US_ASCII))) {
                connection.setSoTimeout(5_000);
                String request = input.readLine();
                boolean signed = false;
                String line;
                while ((line = input.readLine()) != null && !line.isEmpty()) {
                    signed |= line.toLowerCase(Locale.ROOT).startsWith("x-cv-signature: ");
                }
                if (request == null || !request.startsWith("GET /ops/v1/") || !signed) {
                    throw new IOException("Expected a signed GET for the pinned desktop");
                }
                if (directFixture == DirectFixture.OVERVIEW) {
                    JSONObject data = new JSONObject().put("capabilities", new JSONArray())
                            .put("findings", new JSONArray());
                    writeResponse(connection, 200, new JSONObject().put("data", data));
                    if (request.startsWith("GET /ops/v1/snapshot ")) {
                        directSnapshotRead.countDown();
                    }
                    return;
                }
                if (!request.startsWith("GET " + LOCAL_DIAGNOSTIC_PATH + " ")) {
                    throw new IOException("Expected the exact diagnostic task");
                }

                JSONObject job = new JSONObject().put("jobId", "local_diagnostic_test")
                        .put("capabilityId", "ops.diagnostics.bundle.create")
                        .put("status", "completed")
                        .put("evidence", new JSONObject().put("available", true)
                                .put("kind", "diagnostic-bundle-receipt"));
                writeResponse(connection, 200, new JSONObject().put("data", new JSONObject()
                        .put("job", job).put("bundleState", "available")));
                directJobRead.countDown();
            } catch (Exception error) {
                if (!directListener.isClosed()) {
                    failure.compareAndSet(null, error);
                }
            }
        }

        private void respond(Socket socket) {
            PendingReceipt pending = null;
            try (Socket connection = socket;
                 BufferedReader input = new BufferedReader(new InputStreamReader(
                         connection.getInputStream(), StandardCharsets.UTF_8))) {
                connection.setSoTimeout(5_000);
                String line = input.readLine();
                if (line == null) {
                    return;
                }
                String[] request = line.split(" ", 3);
                if (request.length != 3 || !"POST".equals(request[0])) {
                    writeResponse(connection, 403, new JSONObject());
                    return;
                }
                URI destination = URI.create(request[1]);
                if (!OperationsRelayPolicy.isAllowedRequestUrl(destination.toURL())) {
                    writeResponse(connection, 403, new JSONObject());
                    return;
                }
                int length = -1;
                boolean signed = false;
                while ((line = input.readLine()) != null && !line.isEmpty()) {
                    String header = line.toLowerCase(Locale.ROOT);
                    if (header.startsWith("content-length:")) {
                        length = Integer.parseInt(line.substring(line.indexOf(':') + 1).trim());
                    }
                    signed |= header.startsWith("x-cv-signature: ");
                }
                if (length < 1 || length > 2_048 || !signed) {
                    throw new IOException("Expected an authenticated, bounded relay POST");
                }
                char[] body = new char[length];
                for (int cursor = 0; cursor < length; ) {
                    int read = input.read(body, cursor, length - cursor);
                    if (read < 0) {
                        throw new IOException("Incomplete relay request");
                    }
                    cursor += read;
                }
                String path = destination.getPath();
                if ((RELAY_PATH + "hosts/" + hostId + "/snapshot").equals(path)) {
                    SnapshotReply reply = snapshotReply;
                    if (reply == SnapshotReply.UNAUTHORIZED) {
                        writeResponse(connection, 401,
                                new JSONObject().put("error", "unknown_or_revoked_device"));
                    } else {
                        writeResponse(connection, 200, snapshotResponse(reply));
                    }
                    relaySnapshotRead.countDown();
                } else if (allowSubmission && (RELAY_PATH + "tasks").equals(path)) {
                    JSONObject created = new JSONObject(new String(body));
                    String idempotencyKey = created.optString("idempotencyKey", "");
                    if (!hostId.equals(created.optString("hostId"))
                            || !capability.equals(created.optString("capabilityId"))
                            || created.getJSONObject("payload").length() != 0
                            || !OperationsRelayPolicy.isSafeIdentifier(idempotencyKey)
                            || !taskIdempotency.compareAndSet(IDEMPOTENCY_KEY, idempotencyKey)) {
                        throw new IOException("Unexpected or duplicate fake task submission");
                    }
                    PendingSubmission submitted = new PendingSubmission(idempotencyKey);
                    submissions.add(submitted);
                    if (submitted.acknowledge.await(12L, TimeUnit.SECONDS)) {
                        writeResponse(connection, 200, new JSONObject().put("taskId", TASK_ID));
                    }
                } else if ((RELAY_PATH + "tasks/" + TASK_ID).equals(path)) {
                    if (!hostId.equals(new JSONObject(new String(body)).optString("hostId"))) {
                        throw new IOException("The app queried the task for the wrong host");
                    }
                    pending = new PendingReceipt();
                    pendingReceipts.add(pending);
                    String status = pending.statuses.poll(20L, TimeUnit.SECONDS);
                    if (status != null) {
                        writeResponse(connection, 200, taskResponse(status));
                    }
                } else {
                    throw new IOException("Unexpected relay request in a read-only test: " + path);
                }
            } catch (InterruptedException closed) {
                Thread.currentThread().interrupt();
            } catch (SocketException disconnected) {
                if (pending == null && !listener.isClosed()) {
                    failure.compareAndSet(null, disconnected);
                }
            } catch (Exception ex) {
                if (!listener.isClosed()) {
                    failure.compareAndSet(null, ex);
                }
            } finally {
                if (pending != null) {
                    pending.finished.countDown();
                }
            }
        }

        private JSONObject snapshotResponse(SnapshotReply reply) throws Exception {
            long signedAt = System.currentTimeMillis() / 1_000L;
            if (reply == SnapshotReply.STALE) {
                signedAt -= 3_600L;
            }
            JSONObject signed = new JSONObject()
                    .put("hostId", hostId)
                    .put("appVersion", "3.96")
                    .put("status", "online")
                    .put("capabilities", new JSONArray().put(capability))
                    .put("snapshot", new JSONObject().put("isRunning", true))
                    .put("signedAt", signedAt);
            return new JSONObject()
                    .put("hostCertificateDer", certificateDer)
                    .put("hostEnvelope", envelope("colorvision-relay-snapshot-v1", signed));
        }

        private JSONObject taskResponse(String status) throws Exception {
            JSONArray receipts = new JSONArray();
            if (!"queued".equals(status)) {
                JSONObject evidence = new JSONObject();
                if (DIAGNOSTICS.equals(capability)) {
                    String kind = "awaiting_local_consent".equals(status)
                            ? "diagnostics-request-review-v1" : "diagnostics-request-result-v1";
                    evidence.put("kind", kind);
                }
                JSONObject signed = new JSONObject()
                        .put("hostId", hostId)
                        .put("taskId", TASK_ID)
                        .put("idempotencyKey", taskIdempotency.get())
                        .put("status", status)
                        .put("evidence", evidence)
                        .put("signedAt", System.currentTimeMillis() / 1_000L);
                receipts.put(new JSONObject()
                        .put("hostEnvelope", envelope("colorvision-relay-receipt-v1", signed)));
            }
            return new JSONObject()
                    .put("hostCertificateDer", certificateDer)
                    .put("task", new JSONObject()
                            .put("taskId", TASK_ID)
                            .put("status", "completed")
                            .put("receipts", receipts));
        }

        private JSONObject envelope(String domain, JSONObject signed) throws Exception {
            String body = signed.toString();
            Signature signer = Signature.getInstance("SHA256withRSA");
            signer.initSign(signingKey);
            signer.update((domain + "\n" + body).getBytes(StandardCharsets.UTF_8));
            return new JSONObject().put("body", body)
                    .put("signature", Base64.encodeToString(signer.sign(), Base64.NO_WRAP));
        }

        private static void writeResponse(Socket socket, int status, JSONObject result)
                throws IOException {
            byte[] body = result.toString().getBytes(StandardCharsets.UTF_8);
            String reason = status == 200 ? "OK" : status == 401 ? "Unauthorized" : "Forbidden";
            String head = "HTTP/1.1 " + status + " " + reason
                    + "\r\nContent-Type: application/json; charset=utf-8\r\n"
                    + "Connection: close\r\nContent-Length: " + body.length + "\r\n\r\n";
            OutputStream output = socket.getOutputStream();
            output.write(head.getBytes(StandardCharsets.US_ASCII));
            output.write(body);
            output.flush();
        }

        @Override
        public void close() throws Exception {
            ProxySelector.setDefault(previousProxy);
            listener.close();
            if (directListener != null) {
                directListener.close();
            }
            requests.shutdownNow();
            requests.awaitTermination(2L, TimeUnit.SECONDS);
            keyStore.deleteEntry(certificateAlias);
        }
    }
}
