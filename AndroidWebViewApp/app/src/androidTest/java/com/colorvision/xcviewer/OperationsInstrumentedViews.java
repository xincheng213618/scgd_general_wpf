package com.colorvision.xcviewer;

import android.app.Activity;
import android.app.Instrumentation;
import android.view.View;
import android.view.ViewGroup;
import android.view.ViewTreeObserver;
import android.widget.TextView;

import androidx.test.platform.app.InstrumentationRegistry;

import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicReference;

import static org.junit.Assert.assertTrue;

final class OperationsInstrumentedViews {
    private OperationsInstrumentedViews() {
    }

    static boolean awaitText(Activity activity, String text) throws InterruptedException {
        return awaitText(activity, text::contentEquals);
    }

    static boolean awaitTextEndingWith(Activity activity, String suffix) throws InterruptedException {
        return awaitText(activity, text -> text.toString().endsWith(suffix));
    }

    private static boolean awaitText(Activity activity, TextMatcher matcher) throws InterruptedException {
        Instrumentation instrumentation = InstrumentationRegistry.getInstrumentation();
        CountDownLatch rendered = new CountDownLatch(1);
        AtomicReference<ViewTreeObserver> observer = new AtomicReference<>();
        ViewTreeObserver.OnPreDrawListener listener = () -> {
            if (findText(activity.getWindow().getDecorView(), matcher) != null) {
                rendered.countDown();
            }
            return true;
        };
        instrumentation.runOnMainSync(() -> {
            ViewTreeObserver views = activity.getWindow().getDecorView().getViewTreeObserver();
            observer.set(views);
            views.addOnPreDrawListener(listener);
            listener.onPreDraw();
        });
        try {
            return rendered.await(7L, TimeUnit.SECONDS);
        } finally {
            instrumentation.runOnMainSync(() -> {
                ViewTreeObserver views = observer.get();
                if (views.isAlive()) {
                    views.removeOnPreDrawListener(listener);
                }
            });
        }
    }

    static View findText(View view, String text) {
        return findText(view, text::contentEquals);
    }

    private static View findText(View view, TextMatcher matcher) {
        if (!view.isShown()) {
            return null;
        }
        if (view instanceof TextView && matcher.matches(((TextView) view).getText())) {
            return view;
        }
        if (view instanceof ViewGroup) {
            ViewGroup group = (ViewGroup) view;
            for (int index = 0; index < group.getChildCount(); index++) {
                View child = findText(group.getChildAt(index), matcher);
                if (child != null) {
                    return child;
                }
            }
        }
        return null;
    }

    static void clickText(Activity activity, String text) {
        View target = findText(activity.getWindow().getDecorView(), text);
        while (target != null) {
            if (target.isEnabled() && target.hasOnClickListeners()) {
                assertTrue("The app did not accept the action " + text, target.performClick());
                return;
            }
            target = target.getParent() instanceof View ? (View) target.getParent() : null;
        }
        throw new AssertionError("Missing enabled action " + text);
    }

    private interface TextMatcher {
        boolean matches(CharSequence text);
    }
}
