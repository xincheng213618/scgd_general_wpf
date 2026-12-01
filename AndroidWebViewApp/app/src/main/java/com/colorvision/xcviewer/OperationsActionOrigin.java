package com.colorvision.xcviewer;

import java.util.Objects;

/** Identifies the page and pairing on which an operations action was authorized. */
final class OperationsActionOrigin {
    final OperationsForegroundConnectionController.Binding binding;
    final int generation;
    final String destination;
    final String detailPath;
    final boolean relay;

    OperationsActionOrigin(OperationsForegroundConnectionController.Binding binding, int generation,
            String destination, String detailPath, boolean relay) {
        this.binding = binding;
        this.generation = generation;
        this.destination = destination;
        this.detailPath = detailPath;
        this.relay = relay;
    }

    boolean isCurrentPairing(OperationsActionOrigin current, AppPreferences preferences) {
        return binding != null && binding == current.binding
                && preferences.isActiveOperationsPairing(binding.hostId, binding.revision);
    }

    boolean isCurrentPage(OperationsActionOrigin current) {
        return generation == current.generation && relay == current.relay
                && Objects.equals(destination, current.destination)
                && Objects.equals(detailPath, current.detailPath);
    }

    OperationsDirectJobProtocol.Target directTarget(AppPreferences preferences) {
        return new OperationsDirectJobProtocol.Target(
                preferences, binding.direct, binding.hostId, binding.revision);
    }
}
