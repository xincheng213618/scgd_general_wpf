package com.colorvision.xcviewer;

import java.util.concurrent.Executor;
import java.util.concurrent.Future;
import java.util.concurrent.ScheduledExecutorService;
import java.util.concurrent.TimeUnit;

/** Schedules foreground status checks without holding a worker between reads. */
final class OperationsStatusPoller<T> {
    private final ScheduledExecutorService worker;
    private final Executor ui;
    private final ElapsedClock elapsed;
    private final long intervalMilliseconds;
    private Observation<T> current;

    OperationsStatusPoller(
            ScheduledExecutorService worker, Executor ui, ElapsedClock elapsed,
            long intervalMilliseconds) {
        this.worker = worker;
        this.ui = ui;
        this.elapsed = elapsed;
        this.intervalMilliseconds = intervalMilliseconds;
    }

    void follow(StatusSource<T> source, long waitMilliseconds, StopCondition<T> stopCondition,
            Listener<T> listener) {
        stop();
        Observation<T> observation = new Observation<>(
                source, stopCondition, listener, elapsed.now() + waitMilliseconds);
        current = observation;
        schedule(observation, 0L);
    }

    void stop() {
        if (current != null) {
            current.work.cancel(true);
            current = null;
        }
    }

    private void schedule(Observation<T> observation, long delay) {
        observation.work = worker.schedule(() -> {
            try {
                T status = observation.source.read();
                ui.execute(() -> deliver(observation, status, null));
            } catch (Exception ex) {
                ui.execute(() -> deliver(observation, null, ex));
            }
        }, delay, TimeUnit.MILLISECONDS);
    }

    private void deliver(
            Observation<T> observation, T status, Exception error) {
        if (current != observation) {
            return;
        }
        boolean willPoll = error == null
                && !observation.stopCondition.test(status)
                && elapsed.now() + intervalMilliseconds <= observation.deadline;
        if (willPoll) {
            schedule(observation, intervalMilliseconds);
        } else {
            current = null;
        }
        observation.listener.onResult(status, willPoll, error);
    }

    interface StatusSource<T> {
        T read() throws Exception;
    }

    interface StopCondition<T> {
        boolean test(T status);
    }

    interface ElapsedClock {
        long now();
    }

    interface Listener<T> {
        void onResult(T status, boolean willPoll, Exception error);
    }

    private static final class Observation<T> {
        final StatusSource<T> source;
        final StopCondition<T> stopCondition;
        final Listener<T> listener;
        final long deadline;
        Future<?> work;

        Observation(StatusSource<T> source, StopCondition<T> stopCondition,
                Listener<T> listener, long deadline) {
            this.source = source;
            this.stopCondition = stopCondition;
            this.listener = listener;
            this.deadline = deadline;
        }
    }
}
