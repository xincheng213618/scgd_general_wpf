package com.colorvision.xcviewer;

import android.os.Handler;
import android.os.Looper;

import org.json.JSONArray;
import org.json.JSONObject;

import java.util.ArrayList;
import java.util.List;
import java.util.concurrent.Executor;

final class OperationsDirectJobsController {
    private static final String PATH_JOBS = "/ops/v1/jobs";

    private final AppPreferences preferences;
    private final Executor requests;
    private final Host host;
    private final Handler main = new Handler(Looper.getMainLooper());
    private Page visible;

    OperationsDirectJobsController(AppPreferences preferences, Executor requests, Host host) {
        this.preferences = preferences;
        this.requests = requests;
        this.host = host;
    }

    void open(String hostId, String pairingRevision, OperationsApiClient direct) {
        if (direct == null || !preferences.isActiveOperationsPairing(hostId, pairingRevision)) {
            visible = null;
            host.showError(new IllegalStateException("operations_profile_unavailable"));
            return;
        }
        visible = new Page(hostId, pairingRevision, direct);
        load(visible);
    }

    void leavePage() {
        visible = null;
    }

    boolean hasChangedTarget() {
        return visible != null && !preferences.isActiveOperationsPairing(
                visible.hostId, visible.pairingRevision);
    }

    private void load(Page page) {
        if (!ownsPage(page) || page.reading) {
            return;
        }
        page.reading = true;
        host.showBusy();
        requests.execute(() -> {
            try {
                JSONObject response = page.direct.get(PATH_JOBS);
                JSONObject data = response.optJSONObject("data");
                Summary summary = Summary.from(data == null ? response : data);
                main.post(() -> render(page, summary));
            } catch (Exception failure) {
                main.post(() -> {
                    if (ownsPage(page)) {
                        page.reading = false;
                        host.showError(failure);
                    }
                });
            }
        });
    }

    private void render(Page page, Summary summary) {
        if (!ownsPage(page)) {
            return;
        }
        page.reading = false;
        List<Action> actions = new ArrayList<>();
        if (summary.waiting != null) {
            JSONObject job = summary.waiting;
            boolean approved = "approved_mobile".equals(job.optString("status"));
            actions.add(new Action(approved ? "继续执行已批准作业" : "确认并批准此作业",
                    () -> confirmApproval(page, job)));
            if (!approved) {
                actions.add(new Action("拒绝此作业", () -> confirmRejection(page, job)));
            }
        }
        if (summary.diagnostic != null) {
            actions.add(new Action("下载并分享安全诊断包",
                    () -> useEvidence(page, summary.diagnostic, true)));
        }
        if (summary.snapshot != null) {
            actions.add(new Action("下载并预览主窗口快照（单次）",
                    () -> useEvidence(page, summary.snapshot, false)));
        }
        actions.add(new Action("刷新作业状态", () -> load(page)));
        host.render(summary.status(), OperationsJobSummaryPresentation.summaryText(summary.data), actions);
    }

    private void useEvidence(Page page, JSONObject job, boolean diagnostic) {
        if (!ownsPage(page)) {
            return;
        }
        String jobId = job.optString("jobId", "");
        if (diagnostic) {
            host.downloadDiagnostic(jobId);
        } else {
            host.downloadSnapshot(jobId);
        }
    }

    private void confirmApproval(Page page, JSONObject job) {
        if (!ownsPage(page)) {
            return;
        }
        String jobId = job.optString("jobId", "");
        if (jobId.isEmpty()) {
            host.feedback("作业标识无效");
            return;
        }
        String title = job.optString("title", "现场运维作业");
        String target = job.optString("target", "固定运维能力");
        boolean requiresLocalCoSign = job.optBoolean("requiresLocalCoSign", true);
        host.confirm("确认批准：" + title, "作业能力：" + target
                + (requiresLocalCoSign
                ? "\n\n批准只记录这台已配对手机的明确意图，不会立即执行。电脑端仍需本机人员再次确认；未共签前作业保持阻塞。"
                : "\n\n这是固定、无参数的远程动作。确认后会立即执行并写入审计，不需要电脑端再次共签。"),
                "取消", "确认批准", () -> decide(page, jobId, true));
    }

    private void confirmRejection(Page page, JSONObject job) {
        if (!ownsPage(page)) {
            return;
        }
        String jobId = job.optString("jobId", "");
        if (jobId.isEmpty()) {
            host.feedback("作业标识无效");
            return;
        }
        host.confirm("拒绝作业：" + job.optString("title", "现场运维作业"),
                "拒绝后该作业不会由这台手机批准；结果会写入去标识运维审计。",
                "返回", "确认拒绝", () -> decide(page, jobId, false));
    }

    private void decide(Page page, String jobId, boolean approved) {
        if (!ownsPage(page) || page.deciding) {
            return;
        }
        page.deciding = true;
        host.showProgress();
        requests.execute(() -> {
            try {
                if (!preferences.isActiveOperationsPairing(page.hostId, page.pairingRevision)) {
                    return;
                }
                JSONObject decision = new JSONObject();
                decision.put("approved", approved);
                decision.put("reason", approved ? "已配对手机明确确认" : "现场运维人员拒绝");
                JSONObject response = page.direct.post(PATH_JOBS + "/" + jobId + "/decision", decision);
                JSONObject data = response.optJSONObject("data");
                JSONObject job = data == null ? null : data.optJSONObject("job");
                boolean requiresLocalCoSign = job == null || job.optBoolean("requiresLocalCoSign", true);
                boolean completed = job != null && "completed".equals(job.optString("status", ""));
                main.post(() -> {
                    if (ownsPage(page)) {
                        page.deciding = false;
                        host.feedback(!approved ? "作业已拒绝"
                                : requiresLocalCoSign ? "移动审批已记录，仍需电脑端本机共签"
                                : completed ? "远程动作已执行" : "远程动作未执行，请查看作业结果");
                        load(page);
                    }
                });
            } catch (Exception failure) {
                main.post(() -> {
                    if (ownsPage(page)) {
                        page.deciding = false;
                        host.showError(failure);
                    }
                });
            }
        });
    }

    private boolean ownsPage(Page page) {
        return page != null && visible == page && host.isVisible()
                && preferences.isActiveOperationsPairing(page.hostId, page.pairingRevision);
    }

    interface Host {
        boolean isVisible();
        void showBusy();
        void showProgress();
        void render(String state, String details, List<Action> actions);
        void showError(Exception failure);
        void feedback(String message);
        void confirm(String title, String body, String cancel, String positive, Runnable confirmed);
        void downloadDiagnostic(String jobId);
        void downloadSnapshot(String jobId);
    }

    static final class Action {
        final String label;
        final Runnable invoke;

        Action(String label, Runnable invoke) {
            this.label = label;
            this.invoke = invoke;
        }
    }

    private static final class Page {
        final String hostId;
        final String pairingRevision;
        final OperationsApiClient direct;
        boolean reading;
        boolean deciding;

        Page(String hostId, String pairingRevision, OperationsApiClient direct) {
            this.hostId = hostId;
            this.pairingRevision = pairingRevision;
            this.direct = direct;
        }
    }

    private static final class Summary {
        final JSONObject data;
        JSONObject waiting;
        JSONObject diagnostic;
        JSONObject snapshot;

        private Summary(JSONObject data) {
            this.data = data;
        }

        static Summary from(JSONObject data) {
            Summary summary = new Summary(data);
            JSONArray jobs = data.optJSONArray("jobs");
            if (jobs == null) {
                return summary;
            }
            for (int index = 0; index < jobs.length(); index++) {
                JSONObject job = jobs.optJSONObject(index);
                if (job == null) {
                    continue;
                }
                String status = job.optString("status");
                if (summary.waiting == null && ("awaiting_mobile_approval".equals(status)
                        || "approved_mobile".equals(status))) {
                    summary.waiting = job;
                }
                JSONObject evidence = job.optJSONObject("evidence");
                if (!"completed".equals(status) || evidence == null || !evidence.optBoolean("available")) {
                    continue;
                }
                String capability = job.optString("capabilityId");
                String kind = evidence.optString("kind");
                if (summary.diagnostic == null && "ops.diagnostics.bundle.create".equals(capability)
                        && "diagnostic-bundle-receipt".equals(kind)) {
                    summary.diagnostic = job;
                } else if (summary.snapshot == null && "ops.window.snapshot.capture".equals(capability)
                        && "window-snapshot-receipt".equals(kind)) {
                    summary.snapshot = job;
                }
            }
            return summary;
        }

        String status() {
            if (waiting != null) {
                return "发现待移动审批作业";
            }
            if (snapshot != null) {
                return "主窗口安全快照可读取一次";
            }
            return diagnostic == null ? "当前没有待移动审批作业" : "安全诊断包可下载";
        }
    }
}
