using ColorVision.UI.Authorizations;

namespace ColorVision.UI.Tests;

public sealed class AccessControlPolicyTests
{
    [Fact]
    public void MissingContextDeniesProtectedActionsWithoutChangingStandaloneDefaults()
    {
        using var scope = new AuthorizationScope();
        Assert.Equal(PermissionMode.Administrator, new Authorization().PermissionMode);
        Authorization.Instance = null!;

        AccessDecision decision = AccessControl.Evaluate("test.protected", PermissionMode.Administrator);
        Assert.False(decision.Allowed);
        Assert.Equal("identity_unavailable", decision.ReasonCode);
        Assert.Null(AccessControl.CurrentSubject.Role);
        Assert.True(AccessControl.Check(() => { })); // Unattributed legacy actions remain public.
        AccessDeniedException error = Assert.Throws<AccessDeniedException>(() =>
            AccessControl.Demand("test.protected", PermissionMode.Administrator, "device-A"));
        Assert.Equal("identity_unavailable", error.ReasonCode);
        Assert.Equal("device-A", error.Request.ResourceId);
    }

    [Theory]
    [InlineData(-999, 0)]
    [InlineData(0, 999)]
    public void UndefinedEnumValuesCannotGainAccessByNumericOrdering(int role, int requirement)
    {
        using var scope = new AuthorizationScope();
        AccessDecision decision = AccessControl.Evaluate("test.protected", (PermissionMode)requirement,
            subject: new AccessSubject(null, (PermissionMode)role));
        Assert.False(decision.Allowed);
        Assert.Equal("invalid_permission", decision.ReasonCode);
    }

    [Fact]
    public void PolicyFailuresAndInvalidActionIdsFailClosed()
    {
        using var scope = new AuthorizationScope();
        AccessControl.Policy = new RecordingPolicy(_ => throw new InvalidOperationException("Unavailable provider"));
        Assert.Equal("policy_unavailable", AccessControl.Evaluate("test.action", PermissionMode.Guest).ReasonCode);
        AccessDeniedException error = Assert.Throws<AccessDeniedException>(() =>
            AccessControl.Demand("test.action", PermissionMode.Guest));
        Assert.Equal("policy_unavailable", error.ReasonCode);
        Assert.Equal("invalid_action", AccessControl.Evaluate(" ", PermissionMode.Guest).ReasonCode);
    }

    private sealed class RecordingPolicy(Func<AccessRequest, AccessDecision> evaluate) : IAccessPolicy
    {
        public List<AccessRequest> Requests { get; } = [];
        public AccessDecision Evaluate(AccessRequest request)
        {
            Requests.Add(request);
            return evaluate(request);
        }
    }

    private sealed class AuthorizationScope : IDisposable
    {
        private readonly Authorization previous = Authorization.Instance;
        private readonly IAccessPolicy previousPolicy = AccessControl.Policy;
        public void Dispose()
        {
            AccessControl.Policy = previousPolicy;
            Authorization.Instance = previous;
        }
    }
}
