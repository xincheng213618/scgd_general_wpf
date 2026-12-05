package com.colorvision.xcviewer;

import android.app.Activity;
import android.view.View;
import android.widget.Button;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.Toast;

import com.google.android.material.button.MaterialButton;

final class OperationsSupportView implements OperationsSupportController.Host {
    private final Activity activity;
    private final OperationsActivityLayout layout;
    private final OperationsLocalPageActions pageActions;

    OperationsSupportView(Activity activity, OperationsActivityLayout layout, OperationsLocalPageActions pageActions) {
        this.activity = activity;
        this.layout = layout;
        this.pageActions = pageActions;
    }

    @Override
    public void showBusy() {
        showProgress();
        layout.state.setText("正在刷新受控支持会话…");
    }

    @Override
    public void showProgress() {
        layout.progress.setVisibility(View.VISIBLE);
    }

    @Override
    public void render(String status, String description, boolean empty, Runnable request,
            OperationsSupportController.MessageSender send, Runnable refresh) {
        layout.progress.setVisibility(View.GONE);
        layout.title.setTitle("引导支持会话");
        layout.actions.removeAllViews();
        if (empty) {
            layout.state.setText(R.string.operations_support_empty_state);
            layout.details.setText(activity.getString(R.string.operations_support_empty_details, description));
        } else {
            layout.state.setText(status);
            layout.details.setText(description);
        }
        if (request != null) {
            layout.addStandaloneAction(activity.getString(R.string.operations_support_request), request);
        } else if (send != null) {
            addComposer(send);
        }
        layout.addStandaloneAction("立即刷新会话", refresh);
        layout.addStandaloneAction(pageActions.backLabel(), pageActions::back);
    }

    private void addComposer(OperationsSupportController.MessageSender send) {
        EditText input = new EditText(activity);
        input.setHint("输入有限现场说明（最多 500 字，请勿发送密码或客户数据）");
        input.setMinLines(2);
        input.setMaxLines(4);
        LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        params.setMargins(0, 0, 0, Math.round(10 * activity.getResources().getDisplayMetrics().density));
        layout.actions.addView(input, params);
        layout.addStandaloneAction("发送到已同意的支持会话", () -> send.send(input.getText().toString()));
    }

    @Override
    public void confirmRequest(Runnable submit) {
        pageActions.confirm("申请引导支持",
                "申请 15 分钟有限文本会话。电脑端必须本机同意；不开放远程桌面、命令或文件。",
                "取消", "提交申请", submit);
    }

    @Override
    public void feedback(String message, boolean longDuration) {
        Toast.makeText(activity, message, longDuration ? Toast.LENGTH_LONG : Toast.LENGTH_SHORT).show();
    }

    @Override
    public void showError(Exception failure) {
        pageActions.showError(failure);
    }
}
