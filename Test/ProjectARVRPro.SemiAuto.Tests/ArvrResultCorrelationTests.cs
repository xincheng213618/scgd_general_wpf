using ProjectARVRPro.SemiAuto.Automation;

namespace ProjectARVRPro.SemiAuto.Tests;

public class ArvrResultCorrelationTests
{
    [Theory]
    [InlineData("ProjectARVRInit", "SwitchPG", "HOST-LOCKED")]
    [InlineData("RunAll", "RunAll", "HOST-GENERATED")]
    public void EarlierFinalsAreSelectedUsingTheServerSerialNumber(string requestEvent, string responseEvent, string resolvedSerialNumber)
    {
        var correlation = new ArvrResultCorrelation(requestEvent, "request-id");

        Assert.Equal(ArvrFinalDisposition.Defer, correlation.ObserveFinal("OLD", "old-result"));
        Assert.Equal(ArvrFinalDisposition.Defer, correlation.ObserveFinal(resolvedSerialNumber, "correct-result"));
        Assert.Equal(ArvrFinalDisposition.Defer, correlation.ObserveFinal("OTHER", "another-result"));

        Assert.Equal("correct-result", correlation.ObserveResponse(responseEvent, "request-id", "0", resolvedSerialNumber));
        Assert.Equal(resolvedSerialNumber, correlation.ConfirmedSerialNumber);
        Assert.Null(correlation.UnconfirmedFinal);
    }

    [Fact]
    public void WrongFinalDoesNotBecomeFallbackOnceTheRunIsConfirmed()
    {
        var correlation = new ArvrResultCorrelation("RunAll", "request-id");
        Assert.Equal(ArvrFinalDisposition.Defer, correlation.ObserveFinal("OTHER", "old-result"));
        Assert.Equal(1, correlation.PendingFinalCount);

        Assert.Null(correlation.ObserveResponse("RunAll", "request-id", "0", "SN-1"));
        Assert.Null(correlation.UnconfirmedFinal);
        Assert.Equal(0, correlation.PendingFinalCount);
        Assert.Equal(ArvrFinalDisposition.Ignore, correlation.ObserveFinal("sn-1", "wrong-case"));
        Assert.Equal(ArvrFinalDisposition.Ignore, correlation.ObserveFinal("OTHER", "wrong-after-ack"));
        Assert.Equal(ArvrFinalDisposition.Accept, correlation.ObserveFinal("SN-1", "right-after-ack"));
    }

    [Theory]
    [InlineData("RunAll", "other-id", "0")]
    [InlineData("RunAll", "other-id", "-4")]
    [InlineData("RunAll", "", "-4")]
    [InlineData("SwitchPG", "request-id", "0")]
    [InlineData("SwitchPG", "request-id", "-3")]
    [InlineData("RunAll", "request-id", "")]
    public void UnrelatedOrUnsuccessfulResponseKeepsTheLegacyFallback(string eventName, string msgId, string code)
    {
        var correlation = new ArvrResultCorrelation("RunAll", "request-id");
        Assert.Equal(ArvrFinalDisposition.Defer, correlation.ObserveFinal("SN-1", "first-result"));

        Assert.Null(correlation.ObserveResponse(eventName, msgId, code, "OTHER"));
        Assert.False(correlation.StartRejected);
        Assert.Null(correlation.ConfirmedSerialNumber);
        Assert.Equal(ArvrFinalDisposition.Defer, correlation.ObserveFinal("SN-2", "later-result"));
        Assert.Equal("first-result", correlation.UnconfirmedFinal);
    }

    [Theory]
    [InlineData("RunAll", "RunAll", "-4")]
    [InlineData("ProjectARVRInit", "SwitchPG", "-2")]
    [InlineData("ProjectARVRInit", "SwitchPG", "-1")]
    public void MatchingRejectionDiscardsEarlierAndLaterFinals(string requestEvent, string successEvent, string code)
    {
        var correlation = new ArvrResultCorrelation(requestEvent, "request-id");
        Assert.Equal(ArvrFinalDisposition.Defer, correlation.ObserveFinal("OTHER", "earlier-result"));

        Assert.Null(correlation.ObserveResponse(requestEvent, "request-id", code, "SN-1"));
        Assert.True(correlation.StartRejected);
        Assert.Equal(0, correlation.PendingFinalCount);
        Assert.Null(correlation.UnconfirmedFinal);
        Assert.Null(correlation.ObserveResponse(successEvent, "request-id", "0", "SN-1"));
        Assert.Equal(ArvrFinalDisposition.Ignore, correlation.ObserveFinal("SN-1", "later-result"));
    }

    [Fact]
    public void RepeatedRejectionDoesNotReplaceAnAcceptedStart()
    {
        var correlation = new ArvrResultCorrelation("RunAll", "request-id");
        Assert.Null(correlation.ObserveResponse("RunAll", "request-id", "0", "SN-1"));
        Assert.Null(correlation.ObserveResponse("RunAll", "request-id", "-4", "SN-1"));
        Assert.False(correlation.StartRejected);
        Assert.Equal(ArvrFinalDisposition.Accept, correlation.ObserveFinal("SN-1", "current-result"));
    }

    [Theory]
    [InlineData("", "SN-1")]
    [InlineData("  ", "SN-1")]
    [InlineData("SN-1", "")]
    [InlineData("SN-1", "  ")]
    public void UnknownSerialOnEitherMessageDoesNotRejectTheFinal(string ackSerialNumber, string finalSerialNumber)
    {
        var correlation = new ArvrResultCorrelation("ProjectARVRInit", "request-id");
        Assert.Equal(ArvrFinalDisposition.Defer, correlation.ObserveFinal(finalSerialNumber, "early-result"));

        Assert.Equal("early-result", correlation.ObserveResponse("SwitchPG", "request-id", "0", ackSerialNumber));
        Assert.Equal(ArvrFinalDisposition.Accept, correlation.ObserveFinal(finalSerialNumber, "late-result"));
    }

    [Fact]
    public void SubsequentSwitchMessagesCannotReplaceTheConfirmedSerial()
    {
        var correlation = new ArvrResultCorrelation("ProjectARVRInit", "request-id");

        Assert.Null(correlation.ObserveResponse("SwitchPG", "request-id", "0", "SN-1"));
        Assert.Null(correlation.ObserveResponse("SwitchPG", "", "0", "OTHER"));
        Assert.Null(correlation.ObserveResponse("SwitchPG", "request-id", "0", "OTHER"));
        Assert.Equal("SN-1", correlation.ConfirmedSerialNumber);
        Assert.Equal(ArvrFinalDisposition.Ignore, correlation.ObserveFinal("OTHER", "stale-result"));
    }
}
