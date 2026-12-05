package com.colorvision.xcviewer;

import android.app.Activity;
import android.app.Instrumentation;
import android.content.Context;
import android.content.Intent;
import android.net.Uri;
import android.os.SystemClock;
import android.util.Base64;
import android.view.View;
import android.view.ViewGroup;
import android.widget.TextView;

import androidx.test.core.app.ActivityScenario;
import androidx.test.ext.junit.runners.AndroidJUnit4;
import androidx.test.platform.app.InstrumentationRegistry;

import org.json.JSONObject;
import org.junit.Test;
import org.junit.runner.RunWith;

import java.io.BufferedInputStream;
import java.io.ByteArrayOutputStream;
import java.io.EOFException;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.Proxy;
import java.net.ProxySelector;
import java.net.Socket;
import java.net.SocketAddress;
import java.net.URI;
import java.nio.charset.StandardCharsets;
import java.security.KeyFactory;
import java.security.KeyStore;
import java.security.MessageDigest;
import java.security.PublicKey;
import java.security.Signature;
import java.security.spec.X509EncodedKeySpec;
import java.text.SimpleDateFormat;
import java.util.Collections;
import java.util.Date;
import java.util.HashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.TimeZone;
import java.util.UUID;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.concurrent.atomic.AtomicReference;

import javax.net.ssl.KeyManagerFactory;
import javax.net.ssl.SSLContext;
import javax.net.ssl.SSLServerSocket;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNotNull;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;
import static org.junit.Assume.assumeTrue;

@RunWith(AndroidJUnit4.class)
public final class OperationsPairingRecoveryInstrumentedTest {
    @Test
    public void recreatedAndRelaunchedPairingReadsStatusWithoutClaimingAgain() throws Exception {
        Instrumentation instrumentation = InstrumentationRegistry.getInstrumentation();
        Context target = instrumentation.getTargetContext();
        AppPreferences preferences = new AppPreferences(target);
        assumeTrue("Use an isolated emulator with no paired computers or pending request",
                preferences.getOperationsProfileCount() == 0
                        && preferences.getPendingOperationsPairing() == null);
        String hostId = "pairing_test_" + UUID.randomUUID().toString().replace("-", "");
        boolean watchEnabled = preferences.isOperationsWatchUserEnabled();
        try (PairingHost host = new PairingHost(hostId, preferences, ClaimReply.ACKNOWLEDGED)) {
            preferences.saveOperationsWatchUserEnabled(false);
            Intent scan = new Intent(target, OperationsActivity.class)
                    .putExtra(OperationsActivity.EXTRA_PAIRING_PAYLOAD, host.pairingQr());
            try (ActivityScenario<OperationsActivity> scenario = ActivityScenario.launch(scan)) {
                host.awaitStatusAfter(0);
                OperationsPendingPairing waiting = preferences.getPendingOperationsPairing();
                assertNotNull("The phone did not retain the request", waiting);
                assertTrue(waiting.claimAcknowledged);

                scenario.recreate();
                host.awaitStatusAfter(host.statusReads.get());
                OperationsPendingPairing restored = preferences.getPendingOperationsPairing();
                assertNotNull(restored);
                assertEquals(waiting.attemptId, restored.attemptId);
                assertEquals(waiting.deviceId, restored.deviceId);
                assertEquals("Recreation must not send a fresh claim", 1, host.claims.get());
                scenario.onActivity(activity -> clickButton(activity, "暂停自动检查"));
                OperationsPendingPairing paused = preferences.getPendingOperationsPairing();
                assertNotNull(paused);
                assertTrue(paused.paused);
            }

            try (ActivityScenario<MainActivity> launcher = ActivityScenario.launch(MainActivity.class)) {
                Instrumentation.ActivityMonitor monitor = instrumentation.addMonitor(
                        OperationsActivity.class.getName(), null, false);
                Activity restored;
                try {
                    launcher.onActivity(activity -> clickButton(activity, "继续配对"));
                    restored = monitor.waitForActivityWithTimeout(7_000L);
                } finally {
                    instrumentation.removeMonitor(monitor);
                }
                assertNotNull("The launcher did not reopen the saved pairing", restored);
                try {
                    instrumentation.runOnMainSync(() -> {
                        assertFalse(restored.getIntent().hasExtra(OperationsActivity.EXTRA_PAIRING_PAYLOAD));
                        assertNotNull(findViewWithText(
                                restored.getWindow().getDecorView(), "继续检查", true));
                    });
                    int readsWhilePaused = host.statusReads.get();
                    host.approved.set(true);
                    SystemClock.sleep(PairingApprovalWaitPolicy.POLL_INTERVAL_MILLISECONDS + 250L);
                    assertEquals("Paused pairing must not query in the background",
                            readsWhilePaused, host.statusReads.get());
                    assertEquals(0, preferences.getOperationsProfileCount());
                    instrumentation.runOnMainSync(() -> clickButton(restored, "继续检查"));

                    verifyApprovedProfile(preferences, host);
                } finally {
                    instrumentation.runOnMainSync(restored::finish);
                }
            }
        } finally {
            clearPairingTest(preferences, hostId, watchEnabled);
        }
    }

    @Test
    public void losingClaimReplyRecoversExistingApprovalWithoutSubmittingAgain() throws Exception {
        Context target = InstrumentationRegistry.getInstrumentation().getTargetContext();
        AppPreferences preferences = new AppPreferences(target);
        assumeTrue("Use an isolated emulator with no paired computers or pending request",
                preferences.getOperationsProfileCount() == 0
                        && preferences.getPendingOperationsPairing() == null);
        String hostId = "pairing_test_" + UUID.randomUUID().toString().replace("-", "");
        boolean watchEnabled = preferences.isOperationsWatchUserEnabled();
        try (PairingHost host = new PairingHost(hostId, preferences, ClaimReply.INTERRUPTED)) {
            preferences.saveOperationsWatchUserEnabled(false);
            Intent scan = new Intent(target, OperationsActivity.class)
                    .putExtra(OperationsActivity.EXTRA_PAIRING_PAYLOAD, host.pairingQr());
            try (ActivityScenario<OperationsActivity> scenario = ActivityScenario.launch(scan)) {
                host.awaitStatusAfter(0);
                assertEquals("An unreadable claim response must not trigger another POST",
                        1, host.claims.get());
                assertEquals(0, preferences.getOperationsProfileCount());
                host.approved.set(true);
                verifyApprovedProfile(preferences, host);
            }
        } finally {
            clearPairingTest(preferences, hostId, watchEnabled);
        }
    }

    @Test
    public void rejectedClaimWithMissingStatusClearsTheAttemptWithoutSubmittingAgain()
            throws Exception {
        Context target = InstrumentationRegistry.getInstrumentation().getTargetContext();
        AppPreferences preferences = new AppPreferences(target);
        assumeTrue("Use an isolated emulator with no paired computers or pending request",
                preferences.getOperationsProfileCount() == 0
                        && preferences.getPendingOperationsPairing() == null);
        String hostId = "pairing_test_" + UUID.randomUUID().toString().replace("-", "");
        boolean watchEnabled = preferences.isOperationsWatchUserEnabled();
        try (PairingHost host = new PairingHost(hostId, preferences, ClaimReply.REJECTED)) {
            preferences.saveOperationsWatchUserEnabled(false);
            Intent scan = new Intent(target, OperationsActivity.class)
                    .putExtra(OperationsActivity.EXTRA_PAIRING_PAYLOAD, host.pairingQr());
            try (ActivityScenario<OperationsActivity> scenario = ActivityScenario.launch(scan)) {
                host.awaitStatusAfter(0);
                long deadline = SystemClock.elapsedRealtime() + 5_000L;
                while (preferences.getPendingOperationsPairing() != null
                        && SystemClock.elapsedRealtime() < deadline) {
                    host.checkFailure();
                    SystemClock.sleep(40L);
                }
                assertNull("A rejected claim missing on the desktop should stop waiting",
                        preferences.getPendingOperationsPairing());
                scenario.onActivity(activity -> assertNotNull(
                        "The app should explain why it is no longer waiting",
                        findViewWithText(activity.getWindow().getDecorView(),
                                "配对码不可再提交", false)));
                assertEquals(1, host.claims.get());
                assertEquals(0, preferences.getOperationsProfileCount());
                assertEquals(1L, host.approvedSnapshot.getCount());
                host.checkFailure();
            }
        } finally {
            clearPairingTest(preferences, hostId, watchEnabled);
        }
    }

    private static void verifyApprovedProfile(AppPreferences preferences, PairingHost host)
            throws Exception {
        boolean snapshotReceived = host.approvedSnapshot.await(8L, TimeUnit.SECONDS);
        host.checkFailure();
        assertTrue("Approval was not verified with the same device key", snapshotReceived);
        long deadline = SystemClock.elapsedRealtime() + 5_000L;
        while (!host.hostId.equals(preferences.getOperationsHostId())
                && SystemClock.elapsedRealtime() < deadline) {
            host.checkFailure();
            SystemClock.sleep(40L);
        }
        assertEquals(host.hostId, preferences.getOperationsHostId());
        assertEquals(host.endpoint, preferences.getOperationsEndpoint());
        assertEquals(host.pin, preferences.getOperationsCertificatePin());
        assertEquals(host.claimedPublicKeySpki,
                new OperationsDeviceIdentity(host.hostId).getPublicKeySpki());
        assertNull(preferences.getPendingOperationsPairing());
        assertEquals(1, host.claims.get());
        host.checkFailure();
    }

    private static void clearPairingTest(AppPreferences preferences, String hostId,
            boolean watchEnabled) throws Exception {
        OperationsPendingPairing pending = preferences.getPendingOperationsPairing();
        if (pending != null && hostId.equals(pending.hostId)) {
            preferences.clearPendingOperationsPairing(pending);
        }
        preferences.removeOperationsProfile(hostId);
        preferences.saveOperationsWatchUserEnabled(watchEnabled);
        new OperationsDeviceIdentity(hostId).delete();
    }

    private static void clickButton(Activity activity, String label) {
        View button = findViewWithText(activity.getWindow().getDecorView(), label, true);
        assertNotNull("Missing visible action " + label, button);
        assertTrue("Action rejected " + label, button.performClick());
    }

    private static View findViewWithText(View view, String label, boolean action) {
        if (!view.isShown()) {
            return null;
        }
        if (view instanceof TextView && (!action || (view.isEnabled() && view.hasOnClickListeners()))
                && label.contentEquals(((TextView) view).getText())) {
            return view;
        }
        if (view instanceof ViewGroup) {
            ViewGroup group = (ViewGroup) view;
            for (int index = 0; index < group.getChildCount(); index++) {
                View found = findViewWithText(group.getChildAt(index), label, action);
                if (found != null) {
                    return found;
                }
            }
        }
        return null;
    }

    private enum ClaimReply {
        ACKNOWLEDGED,
        INTERRUPTED,
        REJECTED
    }

    private static final class PairingHost implements AutoCloseable {
        final String endpoint;
        final String pin;
        final AtomicInteger claims = new AtomicInteger();
        final AtomicInteger statusReads = new AtomicInteger();
        final AtomicBoolean approved = new AtomicBoolean();
        final CountDownLatch approvedSnapshot = new CountDownLatch(1);
        volatile String claimedPublicKeySpki;

        private final String hostId;
        private final AppPreferences preferences;
        private final ClaimReply claimReply;
        private final String pairingId = UUID.randomUUID().toString().replace("-", "");
        private final String pairingNonce = Base64.encodeToString(new byte[32],
                Base64.URL_SAFE | Base64.NO_WRAP | Base64.NO_PADDING);
        private final SSLServerSocket listener;
        private final ExecutorService workers = Executors.newCachedThreadPool();
        private final AtomicReference<Exception> failure = new AtomicReference<>();
        private final ProxySelector previousProxy;
        private volatile String claimedDevice;
        private volatile PublicKey claimedKey;

        PairingHost(String hostId, AppPreferences preferences, ClaimReply claimReply)
                throws Exception {
            this.hostId = hostId;
            this.preferences = preferences;
            this.claimReply = claimReply;
            char[] password = "operations-test".toCharArray();
            KeyStore keys = KeyStore.getInstance("PKCS12");
            Context fixture = InstrumentationRegistry.getInstrumentation().getContext();
            try (InputStream input = fixture.getAssets().open("operations-test-loopback.p12")) {
                keys.load(input, password);
            }
            pin = sha256(keys.getCertificate("operations-loopback").getEncoded());
            KeyManagerFactory manager = KeyManagerFactory.getInstance(
                    KeyManagerFactory.getDefaultAlgorithm());
            manager.init(keys, password);
            SSLContext tls = SSLContext.getInstance("TLS");
            tls.init(manager.getKeyManagers(), null, null);
            listener = (SSLServerSocket) tls.getServerSocketFactory().createServerSocket(
                    0, 8, InetAddress.getByName("127.0.0.1"));
            endpoint = "https://127.0.0.1:" + listener.getLocalPort();
            workers.execute(this::accept);

            previousProxy = ProxySelector.getDefault();
            Proxy denied = new Proxy(Proxy.Type.HTTP, new InetSocketAddress("127.0.0.1", 1));
            ProxySelector.setDefault(new ProxySelector() {
                @Override
                public List<Proxy> select(URI target) {
                    boolean loopback = "https".equals(target.getScheme())
                            && "127.0.0.1".equals(target.getHost())
                            && target.getPort() == listener.getLocalPort();
                    return Collections.singletonList(loopback ? Proxy.NO_PROXY : denied);
                }

                @Override
                public void connectFailed(
                        URI uri, SocketAddress address, IOException exception) {
                }
            });
        }

        String pairingQr() throws Exception {
            SimpleDateFormat timestamp = new SimpleDateFormat(
                    "yyyy-MM-dd'T'HH:mm:ss'Z'", Locale.ROOT);
            timestamp.setTimeZone(TimeZone.getTimeZone("UTC"));
            JSONObject payload = new JSONObject().put("version", 1)
                    .put("pairingId", pairingId)
                    .put("nonce", pairingNonce)
                    .put("endpoint", endpoint)
                    .put("hostId", hostId)
                    .put("certificateSha256", pin)
                    .put("expiresAt", timestamp.format(new Date(
                            System.currentTimeMillis() + 120_000L)));
            return "colorvision://pair?payload=" + Base64.encodeToString(
                    payload.toString().getBytes(StandardCharsets.UTF_8),
                    Base64.URL_SAFE | Base64.NO_WRAP | Base64.NO_PADDING);
        }

        void awaitStatusAfter(int previous) {
            long deadline = SystemClock.elapsedRealtime() + 8_000L;
            while (statusReads.get() <= previous && SystemClock.elapsedRealtime() < deadline) {
                checkFailure();
                SystemClock.sleep(40L);
            }
            checkFailure();
            assertTrue("Expected a fresh GET pairing status", statusReads.get() > previous);
        }

        void checkFailure() {
            Exception cause = failure.get();
            if (cause != null) {
                throw new AssertionError("Local pairing fixture failed", cause);
            }
        }

        private void accept() {
            try {
                while (!listener.isClosed()) {
                    Socket connection = listener.accept();
                    workers.execute(() -> reply(connection));
                }
            } catch (IOException closed) {
                if (!listener.isClosed()) {
                    failure.compareAndSet(null, closed);
                }
            }
        }

        private void reply(Socket socket) {
            boolean statusReply = false;
            try (Socket connection = socket;
                 BufferedInputStream input = new BufferedInputStream(connection.getInputStream())) {
                connection.setSoTimeout(5_000);
                String start;
                try {
                    start = line(input);
                } catch (EOFException disconnected) {
                    return;
                }
                String[] request = start.split(" ", 3);
                if (request.length != 3) {
                    throw new IOException("Malformed mock pairing request");
                }
                String method = request[0];
                URI uri = URI.create(request[1]);
                Map<String, String> headers = new HashMap<>();
                String header;
                while (!(header = line(input)).isEmpty()) {
                    int divider = header.indexOf(':');
                    headers.put(header.substring(0, divider).trim().toLowerCase(Locale.ROOT),
                            header.substring(divider + 1).trim());
                }
                String contentLength = headers.get("content-length");
                int length = contentLength == null ? 0 : Integer.parseInt(contentLength);
                if (length < 0 || length > 8_192) {
                    throw new IOException("Unexpected mock pairing request body length");
                }
                byte[] body = new byte[length];
                for (int cursor = 0; cursor < length; ) {
                    int read = input.read(body, cursor, length - cursor);
                    if (read < 0) {
                        throw new EOFException("Incomplete mock pairing body");
                    }
                    cursor += read;
                }

                String path = uri.getPath();
                JSONObject data = new JSONObject();
                String status = "200 OK";
                String errorCode = null;
                if ("/ops/v1/pairing/claim".equals(path) && "POST".equals(method)) {
                    acceptClaim(new JSONObject(new String(body, StandardCharsets.UTF_8)));
                    if (claimReply == ClaimReply.INTERRUPTED) {
                        // The desktop committed the claim. Only its response body is lost.
                        OutputStream output = connection.getOutputStream();
                        output.write(("HTTP/1.1 202 Accepted\r\nContent-Length: 60\r\n"
                                + "Connection: close\r\n\r\n").getBytes(StandardCharsets.US_ASCII));
                        output.flush();
                        return;
                    }
                    if (claimReply == ClaimReply.REJECTED) {
                        status = "400 Bad Request";
                        errorCode = "pairing_challenge_invalid_or_expired";
                    } else {
                        data.put("status", "pending").put("pairingId", pairingId);
                        status = "202 Accepted";
                    }
                } else if ("/ops/v1/pairing/status".equals(path) && "GET".equals(method)) {
                    Uri query = Uri.parse(request[1]);
                    if (claimedDevice == null || query.getQueryParameterNames().size() != 2
                            || !pairingId.equals(query.getQueryParameter("pairingId"))
                            || !claimedDevice.equals(query.getQueryParameter("deviceId"))) {
                        throw new IOException("Pairing status queried with a different identity");
                    }
                    if (claimReply == ClaimReply.INTERRUPTED && statusReads.get() == 0) {
                        OperationsPendingPairing pending = preferences.getPendingOperationsPairing();
                        if (pending == null || pending.claimAcknowledged) {
                            throw new IOException("Unreadable claim response was not recovered as uncertain");
                        }
                    }
                    if (claimReply == ClaimReply.REJECTED) {
                        status = "404 Not Found";
                        errorCode = "pairing_claim_not_found";
                    } else {
                        data.put("status", approved.get() ? "approved" : "pending");
                    }
                    statusReads.incrementAndGet();
                    statusReply = true;
                } else {
                    verifyApprovedRequest(method, path, headers, body);
                    if ("/ops/v1/snapshot".equals(path) && approvedSnapshot.getCount() != 0L) {
                        if (preferences.getOperationsProfileCount() != 0) {
                            throw new IOException("The profile was saved before key verification");
                        }
                        approvedSnapshot.countDown();
                    }
                }
                JSONObject responseBody = errorCode == null
                        ? new JSONObject().put("data", data)
                        : new JSONObject().put("error", new JSONObject().put("code", errorCode));
                byte[] response = responseBody.toString().getBytes(StandardCharsets.UTF_8);
                OutputStream output = connection.getOutputStream();
                output.write(("HTTP/1.1 " + status + "\r\nContent-Type: application/json\r\n"
                        + "Connection: close\r\nContent-Length: " + response.length + "\r\n\r\n")
                        .getBytes(StandardCharsets.US_ASCII));
                output.write(response);
                output.flush();
            } catch (Exception error) {
                if (!listener.isClosed() && !(statusReply && error instanceof IOException)) {
                    failure.compareAndSet(null, error);
                }
            }
        }

        private void acceptClaim(JSONObject claim) throws Exception {
            if (claims.incrementAndGet() != 1 || !pairingId.equals(claim.optString("pairingId"))) {
                throw new IOException("Pairing sent an unexpected or duplicate claim");
            }
            String deviceId = claim.getString("deviceId");
            String name = claim.getString("deviceName");
            OperationsPendingPairing pending = preferences.getPendingOperationsPairing();
            if (pending == null || !pairingId.equals(pending.pairingId)
                    || !deviceId.equals(pending.deviceId)) {
                throw new IOException("Claim was transmitted before its pending record was saved");
            }
            String spki = claim.getString("publicKeySpki");
            PublicKey key = KeyFactory.getInstance("EC").generatePublic(
                    new X509EncodedKeySpec(Base64.decode(spki, Base64.DEFAULT)));
            String canonical = String.join("\n", "colorvision-pair-v1", pairingId, pairingNonce,
                    hostId, endpoint, deviceId, name);
            verifySignature(key, canonical, claim.getString("signature"));
            claimedKey = key;
            claimedPublicKeySpki = spki;
            claimedDevice = deviceId;
        }

        private void verifyApprovedRequest(String method, String path,
                Map<String, String> headers, byte[] body) throws Exception {
            if (!approved.get() || !path.startsWith("/ops/v1/")
                    || !claimedDevice.equals(headers.get("x-cv-device-id"))) {
                throw new IOException("Unexpected request before the same device was approved");
            }
            String canonical = String.join("\n", method, path, headers.get("x-cv-timestamp"),
                    headers.get("x-cv-nonce"), sha256(body));
            verifySignature(claimedKey, canonical, headers.get("x-cv-signature"));
        }

        private static void verifySignature(PublicKey key, String canonical, String signature)
                throws Exception {
            Signature verifier = Signature.getInstance("SHA256withECDSA");
            verifier.initVerify(key);
            verifier.update(canonical.getBytes(StandardCharsets.UTF_8));
            if (!verifier.verify(Base64.decode(signature, Base64.DEFAULT))) {
                throw new IOException("Device signature did not match the original claimed key");
            }
        }

        private static String line(InputStream input) throws IOException {
            ByteArrayOutputStream bytes = new ByteArrayOutputStream();
            for (int value; (value = input.read()) != -1; ) {
                if (value == '\n') {
                    return bytes.toString("US-ASCII");
                }
                if (value != '\r') {
                    bytes.write(value);
                }
            }
            throw new EOFException("Incomplete mock pairing headers");
        }

        private static String sha256(byte[] bytes) throws Exception {
            StringBuilder hex = new StringBuilder();
            for (byte value : MessageDigest.getInstance("SHA-256").digest(bytes)) {
                hex.append(String.format(Locale.ROOT, "%02x", value & 0xff));
            }
            return hex.toString();
        }

        @Override
        public void close() throws Exception {
            ProxySelector.setDefault(previousProxy);
            listener.close();
            workers.shutdownNow();
            workers.awaitTermination(2L, TimeUnit.SECONDS);
        }
    }
}
