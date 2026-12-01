package com.colorvision.xcviewer;

import org.junit.Test;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertTrue;

public class OperationsConnectionPreferenceTest {
    @Test
    public void directIsTheSafeDefaultAndRelayMustBeExplicit() {
        assertEquals(OperationsConnectionPreference.DIRECT,
                OperationsConnectionPreference.normalize(null));
        assertEquals(OperationsConnectionPreference.DIRECT,
                OperationsConnectionPreference.normalize(""));
        assertEquals(OperationsConnectionPreference.DIRECT,
                OperationsConnectionPreference.normalize("automatic"));
        assertFalse(OperationsConnectionPreference.prefersRelay("direct"));
        assertTrue(OperationsConnectionPreference.prefersRelay("relay"));
    }
}
