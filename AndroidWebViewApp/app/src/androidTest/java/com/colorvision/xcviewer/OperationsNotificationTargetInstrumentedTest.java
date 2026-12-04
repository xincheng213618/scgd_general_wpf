package com.colorvision.xcviewer;

import android.content.Context;
import android.content.Intent;
import android.net.Uri;

import androidx.test.core.app.ActivityScenario;
import androidx.test.ext.junit.runners.AndroidJUnit4;
import androidx.test.platform.app.InstrumentationRegistry;

import org.junit.Test;
import org.junit.runner.RunWith;

import java.lang.reflect.Field;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;
import static org.junit.Assume.assumeTrue;

@RunWith(AndroidJUnit4.class)
public final class OperationsNotificationTargetInstrumentedTest {
    private static final String REMOVED = "notification_test_removed";
    private static final String CURRENT = "notification_test_current";
    private static final String ENDPOINT = "https://127.0.0.1:5443";
    private static final String PIN = "a".repeat(64);

    @Test
    public void removedNormalAndTestReminderCannotFocusCurrentComputerOnColdOrWarmOpen() {
        Context context = InstrumentationRegistry.getInstrumentation().getTargetContext();
        AppPreferences preferences = new AppPreferences(context);
        assumeTrue("Use an isolated emulator with no paired computers or pending request",
                preferences.getOperationsProfileCount() == 0
                        && preferences.getPendingOperationsPairing() == null);
        boolean watchEnabled = preferences.isOperationsWatchUserEnabled();
        try {
            preferences.saveOperationsWatchUserEnabled(false);
            assertTrue(preferences.saveOperationsProfile(ENDPOINT, PIN, REMOVED));
            assertTrue(preferences.saveOperationsProfile(ENDPOINT, PIN, CURRENT));
            removeProfile(preferences, REMOVED);
            for (String route : new String[]{"attention/", "reminder-test/"}) {
                try (ActivityScenario<OperationsActivity> scenario =
                             ActivityScenario.launch(reminder(context, route))) {
                    scenario.onActivity(activity -> {
                        OperationsTargetCoordinator coordinator = field(
                                activity, "targets", OperationsTargetCoordinator.class);
                        OperationsForegroundConnectionController connection = field(
                                activity, "connection", OperationsForegroundConnectionController.class);
                        assertEquals(CURRENT, preferences.getOperationsHostId());
                        assertEquals("", coordinator.attentionFocus());
                        assertEquals("", connection.requestedDestination());
                        coordinator.setAttentionFocus(OperationsWatchPolicy.ATTENTION_ERRORS);
                        Intent warmReminder = reminder(context, route);
                        activity.onNewIntent(warmReminder);
                        assertEquals(CURRENT, preferences.getOperationsHostId());
                        assertEquals(OperationsWatchPolicy.ATTENTION_ERRORS, coordinator.attentionFocus());
                        assertEquals("", connection.requestedDestination());
                        assertFalse(warmReminder.hasExtra(OperationsActivity.EXTRA_SELECT_HOST_ID));
                    });
                }
            }
        } finally {
            removeProfile(preferences, REMOVED);
            removeProfile(preferences, CURRENT);
            preferences.saveOperationsWatchUserEnabled(watchEnabled);
        }
    }

    private static Intent reminder(Context context, String route) {
        return new Intent(context, OperationsActivity.class)
                .addFlags(Intent.FLAG_ACTIVITY_CLEAR_TOP | Intent.FLAG_ACTIVITY_SINGLE_TOP)
                .setData(Uri.parse("colorvision://operations/" + route + REMOVED))
                .putExtra(OperationsActivity.EXTRA_SELECT_HOST_ID, REMOVED)
                .putExtra(OperationsActivity.EXTRA_OPEN_DESTINATION, OperationsDestinationState.TRIAGE)
                .putExtra(OperationsActivity.EXTRA_ATTENTION_FOCUS, OperationsWatchPolicy.ATTENTION_CRITICAL);
    }

    private static void removeProfile(AppPreferences preferences, String hostId) {
        String revision = preferences.getOperationsPairingRevision(hostId);
        if (revision != null) {
            preferences.removeOperationsProfileIfCurrent(hostId, revision, () -> { });
        }
    }

    private static <T> T field(OperationsActivity activity, String name, Class<T> type) {
        try {
            Field field = OperationsActivity.class.getDeclaredField(name);
            field.setAccessible(true);
            return type.cast(field.get(activity));
        } catch (ReflectiveOperationException error) {
            throw new AssertionError(error);
        }
    }
}
