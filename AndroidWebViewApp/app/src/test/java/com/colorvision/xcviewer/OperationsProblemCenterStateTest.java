package com.colorvision.xcviewer;

import org.json.JSONObject;
import org.junit.Test;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertSame;
import static org.junit.Assert.assertTrue;

public final class OperationsProblemCenterStateTest {
    @Test
    public void lateSuccessAndFailureCannotCompleteANewVisit() {
        OperationsProblemCenterState state = new OperationsProblemCenterState();
        state.enter("workstation", false, null);
        OperationsProblemCenterState.Request previous = state.beginRefresh();

        state.leave();
        state.enter("workstation", false, null);
        OperationsProblemCenterState.Request current = state.beginRefresh();
        assertFalse(state.finish(previous, new JSONObject(), null));
        assertFalse(state.finish(previous, null, "timeout"));
        assertTrue(state.isRefreshing());
        assertNull(state.report());
        assertNull(state.error());

        JSONObject currentReport = new JSONObject();
        assertTrue(state.finish(current, currentReport, null));
        assertSame(currentReport, state.report());
    }

    @Test
    public void failureRetainsReportAndRetryReplacesIt() {
        OperationsProblemCenterState state = new OperationsProblemCenterState();
        JSONObject initialReport = new JSONObject();
        state.enter("workstation", true, initialReport);
        OperationsProblemCenterState.Request request = state.beginRefresh();
        assertNull(state.beginRefresh());
        assertTrue(state.finish(request, null, "timeout"));
        assertSame(initialReport, state.report());
        assertEquals("timeout", state.error());

        OperationsProblemCenterState.Request retry = state.beginRefresh();
        assertNull(state.error());
        JSONObject updatedReport = new JSONObject();
        assertTrue(state.finish(retry, updatedReport, null));
        assertSame(updatedReport, state.report());
    }

    @Test
    public void switchingHostOrTransportStartsWithItsOwnEvidence() {
        OperationsProblemCenterState state = new OperationsProblemCenterState();
        state.enter("workstation-a", false, new JSONObject());
        OperationsProblemCenterState.Request previous = state.beginRefresh();
        assertEquals("workstation-a", previous.hostId);
        assertFalse(previous.relay);

        JSONObject relayReport = new JSONObject();
        state.enter("workstation-b", true, relayReport);
        OperationsProblemCenterState.Request current = state.beginRefresh();
        assertEquals("workstation-b", current.hostId);
        assertTrue(current.relay);
        assertFalse(state.finish(previous, new JSONObject(), null));
        assertSame(relayReport, state.report());
    }

    @Test
    public void freshDetailReviewSupersedesAnInFlightPageReport() {
        OperationsProblemCenterState state = new OperationsProblemCenterState();
        state.enter("workstation", false, new JSONObject());
        OperationsProblemCenterState.Request previous = state.beginRefresh();
        JSONObject detailReport = new JSONObject();

        state.replaceReport(detailReport);
        assertFalse(state.isRefreshing());
        assertFalse(state.finish(previous, new JSONObject(), null));
        assertSame(detailReport, state.report());
    }
}
