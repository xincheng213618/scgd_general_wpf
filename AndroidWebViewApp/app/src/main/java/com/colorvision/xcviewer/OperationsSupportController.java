package com.colorvision.xcviewer;

import android.os.Handler;
import android.os.Looper;

import org.json.JSONArray;
import org.json.JSONObject;

import java.util.concurrent.Executor;

final class OperationsSupportController {
    private static final String PATH_SESSIONS = "/ops/v1/support-sessions";
    private static final long APPROVAL_REFRESH_MILLISECONDS = 5_000L;

    private final AppPreferences preferences;
    private final Executor requests;
    private final Host host;
    private final Handler main = new Handler(Looper.getMainLooper());
    private final Runnable refresh = () -> load(false);
    private Page visible;
    private boolean resumed;

    OperationsSupportController(AppPreferences preferences, Executor requests, Host host) {
        this.preferences = preferences;
        this.requests = requests;
        this.host = host;
    }

    void open(String hostId, String pairingRevision, OperationsApiClient direct) {
        leavePage();
        if (direct == null || !preferences.isActiveOperationsPairing(hostId, pairingRevision)) {
            host.showError(new IllegalStateException("operations_profile_unavailable"));
            return;
        }
        visible = new Page(hostId, pairingRevision, direct);
        load(true);
    }

    void leavePage() {
        main.removeCallbacks(refresh);
        visible = null;
    }

    boolean hasChangedTarget() {
        return visible != null && !ownsPage(visible);
    }

    void onPause() {
        resumed = false;
        main.removeCallbacks(refresh);
    }

    void onResume() {
        resumed = true;
        scheduleRefresh();
    }

    private void load(boolean showBusy) {
        Page page = visible;
        if (!ownsPage(page) || page.reading) {
            return;
        }
        main.removeCallbacks(refresh);
        page.reading = true;
        if (showBusy) {
            host.showBusy();
        }
        requests.execute(() -> {
            try {
                JSONObject sessions = page.direct.get(PATH_SESSIONS).optJSONObject("data");
                if (sessions == null) {
                    throw new IllegalStateException("incomplete_support_response");
                }
                JSONObject selected = selectSession(sessions.optJSONArray("sessions"));
                String sessionId = selected == null ? "" : selected.optString("sessionId", "");
                JSONObject messages = sessionId.isEmpty() ? null
                        : page.direct.get(messagesPath(sessionId)).optJSONObject("data");
                main.post(() -> render(page, sessions, selected, messages));
            } catch (Exception error) {
                main.post(() -> {
                    if (ownsPage(page)) {
                        page.reading = false;
                        host.showError(error);
                    }
                });
            }
        });
    }

    private void render(Page page, JSONObject sessions, JSONObject selected, JSONObject messages) {
        if (!ownsPage(page)) {
            return;
        }
        page.reading = false;
        JSONObject session = messages == null ? selected : messages.optJSONObject("session");
        String status = session == null ? "" : session.optString("status", "expired");
        page.awaitingApproval = "awaiting_local_consent".equals(status);
        Runnable request = session == null || "expired".equals(status) || "rejected_local".equals(status)
                ? () -> host.confirmRequest(() -> submit(page)) : null;
        MessageSender send = "active".equals(status) && session.optBoolean("canSendMessages", false)
                ? text -> send(page, session.optString("sessionId", ""), text) : null;
        host.render(session == null ? "" : supportStatusLabel(status),
                session == null ? sessions.optString("privacyNotice", "请勿发送密码、密钥或客户数据。")
                        : formatSupportSession(session, messages, sessions),
                session == null, request, send, () -> load(true));
        scheduleRefresh();
    }

    private void scheduleRefresh() {
        main.removeCallbacks(refresh);
        if (resumed && ownsPage(visible) && visible.awaitingApproval) {
            main.postDelayed(refresh, APPROVAL_REFRESH_MILLISECONDS);
        }
    }

    private void submit(Page page) {
        write(page, () -> {
            JSONObject body = new JSONObject();
            body.put("mode", "guided");
            body.put("reason", "现场设备请求引导支持");
            body.put("durationMinutes", 15);
            page.direct.post(PATH_SESSIONS, body);
        }, "支持请求已提交，等待电脑端本机同意", true);
    }

    private void send(Page page, String sessionId, String value) {
        if (!ownsPage(page)) {
            return;
        }
        String text = value == null ? "" : value.trim();
        if (text.isEmpty()) {
            host.feedback("请输入现场说明", false);
            return;
        }
        if (text.length() > 500) {
            host.feedback("现场说明不能超过 500 字", true);
            return;
        }
        write(page, () -> {
            JSONObject body = new JSONObject();
            body.put("text", text);
            page.direct.post(messagesPath(sessionId), body);
        }, "有限消息已发送", false);
    }

    private void write(Page page, Write operation, String feedback, boolean showBusy) {
        if (!ownsPage(page) || page.writing) {
            return;
        }
        page.writing = true;
        host.showProgress();
        requests.execute(() -> {
            try {
                if (!preferences.isActiveOperationsPairing(page.hostId, page.pairingRevision)) {
                    throw new IllegalStateException("operations_target_changed");
                }
                operation.send();
                main.post(() -> {
                    if (ownsPage(page)) {
                        page.writing = false;
                        host.feedback(feedback, showBusy);
                        load(showBusy);
                    }
                });
            } catch (Exception error) {
                main.post(() -> {
                    if (ownsPage(page)) {
                        page.writing = false;
                        host.showError(error);
                    }
                });
            }
        });
    }

    private boolean ownsPage(Page page) {
        return page != null && page == visible
                && preferences.isActiveOperationsPairing(page.hostId, page.pairingRevision);
    }

    private static String messagesPath(String sessionId) {
        return PATH_SESSIONS + "/" + sessionId + "/messages";
    }

    private static JSONObject selectSession(JSONArray sessions) {
        if (sessions == null) {
            return null;
        }
        JSONObject awaiting = null;
        JSONObject fallback = null;
        for (int index = 0; index < sessions.length(); index++) {
            JSONObject session = sessions.optJSONObject(index);
            if (session == null) {
                continue;
            }
            if (fallback == null) {
                fallback = session;
            }
            String status = session.optString("status", "expired");
            if ("active".equals(status)) {
                return session;
            }
            if (awaiting == null && "awaiting_local_consent".equals(status)) {
                awaiting = session;
            }
        }
        return awaiting == null ? fallback : awaiting;
    }

    private static String formatSupportSession(JSONObject session, JSONObject messagesData, JSONObject sessionsData) {
        String status = session.optString("status", "expired");
        StringBuilder text = new StringBuilder();
        text.append("模式：").append(supportModeLabel(session.optString("mode", "guided")))
                .append("\n状态：").append(supportStatusLabel(status))
                .append("\n创建：").append(OperationsTimeFormat.shortTime(session.optString("createdAt", "")))
                .append("\n到期：").append(OperationsTimeFormat.shortTime(session.optString("expiresAt", "")));
        if ("active".equals(status)) {
            text.append("\n剩余：").append(OperationsTimeFormat.formatDuration(session.optInt("remainingSeconds", 0)));
        } else if ("awaiting_local_consent".equals(status)) {
            text.append("\n\n请在电脑端“局域网控制”中本机同意。未同意前，手机和 Web 中继都不能写入消息。");
        }

        JSONArray messages = messagesData == null ? null : messagesData.optJSONArray("messages");
        if (messages != null && messages.length() > 0) {
            text.append("\n\n有限消息");
            for (int index = 0; index < messages.length(); index++) {
                JSONObject message = messages.optJSONObject(index);
                if (message == null) {
                    continue;
                }
                String direction = message.optString("direction", "from_support");
                text.append("\n\n")
                        .append("from_device".equals(direction) ? "现场设备" : "远程支持")
                        .append(" · ").append(OperationsTimeFormat.shortTime(message.optString("createdAt", "")))
                        .append("\n").append(message.optString("text", ""));
            }
        } else if ("active".equals(status)) {
            text.append("\n\n当前还没有消息。");
        }
        String privacy = messagesData == null
                ? sessionsData.optString("privacyNotice", "")
                : messagesData.optString("privacyNotice", sessionsData.optString("privacyNotice", ""));
        if (!privacy.isEmpty()) {
            text.append("\n\n").append(privacy);
        }
        return text.toString();
    }

    private static String supportStatusLabel(String status) {
        switch (status) {
            case "awaiting_local_consent": return "等待电脑端本机同意";
            case "active": return "支持会话已激活";
            case "rejected_local": return "电脑端已拒绝";
            case "expired": return "支持会话已到期";
            default: return "支持会话状态未知";
        }
    }

    private static String supportModeLabel(String mode) {
        return "diagnostics".equals(mode) ? "诊断" : "引导";
    }

    interface Host {
        void showBusy();
        void showProgress();
        void render(String status, String description, boolean empty, Runnable request,
                MessageSender send, Runnable refresh);
        void confirmRequest(Runnable submit);
        void feedback(String message, boolean longDuration);
        void showError(Exception failure);
    }

    interface MessageSender {
        void send(String value);
    }

    private interface Write {
        void send() throws Exception;
    }

    private static final class Page {
        final String hostId;
        final String pairingRevision;
        final OperationsApiClient direct;
        boolean reading;
        boolean writing;
        boolean awaitingApproval;

        Page(String hostId, String pairingRevision, OperationsApiClient direct) {
            this.hostId = hostId;
            this.pairingRevision = pairingRevision;
            this.direct = direct;
        }
    }
}
