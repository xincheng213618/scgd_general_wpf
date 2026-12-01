package com.colorvision.xcviewer;

import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;
import org.junit.After;
import org.junit.Test;

import java.util.ArrayDeque;
import java.util.ArrayList;
import java.util.List;
import java.util.PriorityQueue;
import java.util.concurrent.Delayed;
import java.util.concurrent.FutureTask;
import java.util.concurrent.ScheduledFuture;
import java.util.concurrent.ScheduledThreadPoolExecutor;
import java.util.concurrent.TimeUnit;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertSame;
import static org.junit.Assert.assertTrue;

public final class OperationsStatusPollerTest {
    private static final long INTERVAL_MILLISECONDS = 2_000L;
    private static final OperationsRemoteTaskReceipt NO_RECEIPT =
            OperationsRemoteTaskReceipt.fromVerifiedTask(null);

    private final ManualWorker worker = new ManualWorker();
    private final ArrayDeque<Runnable> ui = new ArrayDeque<>();
    private final List<Result> results = new ArrayList<>();
    private final OperationsStatusPoller<OperationsRemoteTaskReceipt> poller =
            new OperationsStatusPoller<>(
            worker, ui::add, () -> worker.now, INTERVAL_MILLISECONDS);

    @After
    public void shutdown() {
        poller.stop();
        worker.shutdownNow();
    }

    @Test
    public void workerCanRunOtherWorkBetweenScheduledReceiptReads() throws JSONException {
        OperationsRemoteTaskReceipt completed = completedReceipt();
        ArrayDeque<OperationsRemoteTaskReceipt> receipts = new ArrayDeque<>(
                List.of(NO_RECEIPT, completed));
        poller.follow(receipts::remove, INTERVAL_MILLISECONDS,
                OperationsRemoteTaskReceipt::stopsPolling, this::record);

        assertTrue(worker.runReady());
        ui.remove().run();
        assertEquals(List.of(new Result(NO_RECEIPT, true, null)), results);
        assertEquals(1, receipts.size());

        List<String> siblingWork = new ArrayList<>();
        worker.schedule(() -> {
            siblingWork.add("ran");
        }, 0L, TimeUnit.MILLISECONDS);
        assertTrue(worker.runReady());
        assertEquals(List.of("ran"), siblingWork);
        worker.now += INTERVAL_MILLISECONDS - 1L;
        assertFalse(worker.runReady());

        worker.now++;
        assertTrue(worker.runReady());
        ui.remove().run();
        assertEquals(List.of(new Result(NO_RECEIPT, true, null),
                new Result(completed, false, null)), results);
        assertFalse(worker.runReady());
    }

    @Test
    public void stoppedObservationDropsAnAlreadyPostedResult() {
        poller.follow(() -> NO_RECEIPT, INTERVAL_MILLISECONDS,
                OperationsRemoteTaskReceipt::stopsPolling, this::record);
        assertTrue(worker.runReady());
        assertEquals(1, ui.size());

        poller.stop();
        List<Result> replacement = new ArrayList<>();
        poller.follow(() -> NO_RECEIPT, 0L, OperationsRemoteTaskReceipt::stopsPolling, (receipt, again, error) ->
                replacement.add(new Result(receipt, again, error)));
        ui.remove().run();
        assertTrue(results.isEmpty());

        assertTrue(worker.runReady());
        ui.remove().run();
        assertEquals(List.of(new Result(NO_RECEIPT, false, null)), replacement);
    }

    @Test
    public void readErrorEndsAutomaticPollingAfterOneDelivery() {
        Exception outage = new IllegalStateException("connection unavailable");
        poller.follow(() -> {
            throw outage;
        }, 3 * INTERVAL_MILLISECONDS, OperationsRemoteTaskReceipt::stopsPolling, this::record);

        assertTrue(worker.runReady());
        ui.remove().run();
        assertEquals(1, results.size());
        assertNull(results.get(0).receipt);
        assertFalse(results.get(0).again);
        assertSame(outage, results.get(0).error);

        worker.now += 3 * INTERVAL_MILLISECONDS;
        assertFalse(worker.runReady());
        assertTrue(ui.isEmpty());
    }

    @Test
    public void manualReadDeliversOnceEvenWhenTheComputerHasNotReplied() {
        poller.follow(() -> NO_RECEIPT, 0L, OperationsRemoteTaskReceipt::stopsPolling, this::record);
        assertTrue(worker.runReady());
        ui.remove().run();
        assertEquals(List.of(new Result(NO_RECEIPT, false, null)), results);

        worker.now += INTERVAL_MILLISECONDS;
        assertFalse(worker.runReady());
        assertTrue(ui.isEmpty());
    }

    private void record(OperationsRemoteTaskReceipt receipt, boolean again, Exception error) {
        results.add(new Result(receipt, again, error));
    }

    private static OperationsRemoteTaskReceipt completedReceipt() throws JSONException {
        JSONObject receipt = new JSONObject().put("status", "completed")
                .put("signedAt", 1L).put("evidence", new JSONObject());
        return OperationsRemoteTaskReceipt.fromVerifiedTask(new JSONObject()
                .put("receipts", new JSONArray().put(receipt)));
    }

    private record Result(OperationsRemoteTaskReceipt receipt, boolean again, Exception error) {
    }

    private static final class ManualWorker extends ScheduledThreadPoolExecutor {
        private final PriorityQueue<Work> queue = new PriorityQueue<>();
        long now;

        ManualWorker() {
            super(1);
        }

        @Override
        public ScheduledFuture<?> schedule(Runnable command, long delay, TimeUnit unit) {
            Work work = new Work(command, now + unit.toMillis(delay));
            queue.add(work);
            return work;
        }

        boolean runReady() {
            while (!queue.isEmpty() && queue.peek().scheduledAt <= now) {
                Work next = queue.remove();
                if (!next.isCancelled()) {
                    next.run();
                    return true;
                }
            }
            return false;
        }

        private final class Work extends FutureTask<Void> implements ScheduledFuture<Void> {
            final long scheduledAt;

            Work(Runnable command, long scheduledAt) {
                super(command, null);
                this.scheduledAt = scheduledAt;
            }

            @Override
            public long getDelay(TimeUnit unit) {
                return unit.convert(scheduledAt - now, TimeUnit.MILLISECONDS);
            }

            @Override
            public int compareTo(Delayed other) {
                return Long.compare(getDelay(TimeUnit.MILLISECONDS),
                        other.getDelay(TimeUnit.MILLISECONDS));
            }
        }
    }
}
