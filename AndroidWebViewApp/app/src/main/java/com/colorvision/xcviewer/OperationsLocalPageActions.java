package com.colorvision.xcviewer;

interface OperationsLocalPageActions {
    void confirm(String heading, String text, String cancel, String accept, Runnable confirmed);
    String backLabel();
    void back();
    void showError(Exception failure);
}
