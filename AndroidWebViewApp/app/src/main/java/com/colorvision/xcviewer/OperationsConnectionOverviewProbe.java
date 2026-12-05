package com.colorvision.xcviewer;

final class OperationsConnectionOverviewProbe {
    enum Channel {
        CHECKING,
        DIRECT,
        RELAY,
        UNAVAILABLE
    }

    private OperationsConnectionOverviewProbe() {
    }

    static Result checking() {
        return new Result(Channel.CHECKING, false, false, null, null);
    }

    static Result run(
            boolean relayFirst,
            long nowMilliseconds,
            OperationsConnectionProbe.DirectRead directCheck,
            OperationsConnectionProbe.RelayRead relayCheck) {
        OperationsConnectionProbe.Result result = OperationsConnectionProbe.run(
                relayFirst, directCheck, relayCheck, () -> nowMilliseconds);
        Channel channel;
        switch (result.channel) {
            case DIRECT:
                channel = Channel.DIRECT;
                break;
            case RELAY_FRESH:
            case RELAY_STALE:
                channel = Channel.RELAY;
                break;
            default:
                channel = Channel.UNAVAILABLE;
                break;
        }
        return new Result(channel,
                result.channel == OperationsConnectionProbe.Channel.DIRECT
                        || result.channel == OperationsConnectionProbe.Channel.RELAY_FRESH,
                result.channel == OperationsConnectionProbe.Channel.REVOKED,
                result.directFailure, result.relayFailure);
    }

    static final class Result {
        final Channel channel;
        final boolean relayHostFresh;
        final boolean revoked;
        final Exception directFailure;
        final Exception relayFailure;

        Result(
                Channel channel,
                boolean relayHostFresh,
                boolean revoked,
                Exception directFailure,
                Exception relayFailure) {
            this.channel = channel;
            this.relayHostFresh = relayHostFresh;
            this.revoked = revoked;
            this.directFailure = directFailure;
            this.relayFailure = relayFailure;
        }
    }
}
