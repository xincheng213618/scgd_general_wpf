package com.colorvision.xcviewer;

import android.app.Activity;
import android.content.ClipData;
import android.content.Intent;
import android.graphics.Color;
import android.net.Uri;
import android.view.View;
import android.widget.ImageView;
import android.widget.LinearLayout;
import android.widget.Toast;

import java.io.File;

final class OperationsEvidenceView {
    private final Activity activity;
    private final OperationsActivityLayout layout;

    OperationsEvidenceView(Activity activity, OperationsActivityLayout layout) {
        this.activity = activity;
        this.layout = layout;
    }

    void showProgress(String status) {
        layout.progress.setVisibility(View.VISIBLE);
        layout.state.setText(status);
    }

    void feedback(String status) {
        Toast.makeText(activity, status, Toast.LENGTH_LONG).show();
    }

    void showVerifiedDiagnostic(File file, Uri content) {
        layout.progress.setVisibility(View.GONE);
        layout.state.setText("安全诊断包已校验，可选择接收应用");
        layout.details.setText(activity.getString(R.string.operations_diagnostic_bundle_ready_details,
                Math.max(1, Math.round(file.length() / 1024f))));
        shareDiagnostic(content);
    }

    void shareDiagnostic(Uri uri) {
        openShare(uri, "application/zip", "ColorVision 安全诊断包", "分享安全诊断包");
    }

    void showSummary(String report) {
        layout.progress.setVisibility(View.GONE);
        layout.state.setText("安全诊断摘要已生成");
        layout.details.setText(report);
        shareText("ColorVision 安全诊断摘要", report);
    }

    void shareText(String subject, String report) {
        Intent share = new Intent(Intent.ACTION_SEND);
        share.setType("text/plain");
        share.putExtra(Intent.EXTRA_SUBJECT, subject);
        share.putExtra(Intent.EXTRA_TEXT, report);
        activity.startActivity(Intent.createChooser(share, "分享" + subject));
    }

    void showSnapshot(OperationsEvidenceStore.Snapshot snapshot, boolean remote, Boolean consumed,
            String backLabel, Runnable back) {
        layout.progress.setVisibility(View.GONE);
        layout.title.setTitle("主窗口安全快照");
        layout.state.setText(remote ? "端到端加密快照已校验并预览" : "一次性证据已校验并从电脑端销毁");
        showSnapshotReceipt(snapshot.bytes, remote, consumed);
        layout.actions.removeAllViews();

        ImageView preview = new ImageView(activity);
        preview.setContentDescription("ColorVision 主窗口快照预览");
        preview.setAdjustViewBounds(true);
        preview.setMaxHeight(dp(520));
        preview.setScaleType(ImageView.ScaleType.FIT_CENTER);
        preview.setBackgroundColor(Color.rgb(28, 34, 42));
        preview.setImageBitmap(snapshot.bitmap);
        LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        params.setMargins(0, 0, 0, dp(14));
        layout.actions.addView(preview, params);
        layout.addStandaloneAction("分享这张主窗口快照", () -> openShare(snapshot.uri, "image/jpeg",
                "ColorVision 主窗口快照", "分享主窗口快照"));
        layout.addStandaloneAction(backLabel, back);
    }

    void showSnapshotReceipt(int sizeBytes, boolean remote, Boolean consumed) {
        String preview = "已读取 " + Math.max(1, Math.round(sizeBytes / 1024f))
                + " KiB JPEG，仅包含采集时的 ColorVision 主窗口。"
                + "预览副本位于 Android 应用缓存。";
        if (remote) {
            if (consumed == null) {
                preview += "\n\n正在确认从中继删除密文。";
            } else {
                preview += consumed ? "\n\n已确认中继接收消费确认。"
                        : "\n\n中继消费确认暂未送达。密文有效期最长 5 分钟。";
            }
        }
        layout.details.setText(preview);
    }

    private void openShare(Uri uri, String mime, String subject, String chooser) {
        Intent share = new Intent(Intent.ACTION_SEND);
        share.setType(mime);
        share.putExtra(Intent.EXTRA_SUBJECT, subject);
        share.putExtra(Intent.EXTRA_STREAM, uri);
        share.setClipData(ClipData.newRawUri(subject, uri));
        share.addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION);
        activity.startActivity(Intent.createChooser(share, chooser));
    }

    private int dp(int value) {
        return Math.round(value * activity.getResources().getDisplayMetrics().density);
    }
}
