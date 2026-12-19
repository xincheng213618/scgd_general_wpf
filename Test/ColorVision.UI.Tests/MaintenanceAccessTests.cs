using ColorVision.Settings.Maintenance;
using ColorVision.UI.Authorizations;

namespace ColorVision.UI.Tests;

public sealed class MaintenanceAccessTests
{
    [Theory]
    [InlineData(MaintenanceActions.OpenSetup)]
    [InlineData(MaintenanceActions.OpenRecovery)]
    public void MaintenancePreservesTheRequestedActionAndApplicationResource(string actionId)
    {
        IAccessPolicy previous = AccessControl.Policy;
        AccessRequest? captured = null;
        try
        {
            AccessControl.Policy = new TestPolicy(request =>
            {
                captured = request;
                return new(request.ActionId == MaintenanceActions.OpenSetup, "maintenance_policy");
            });

            Assert.Equal(actionId == MaintenanceActions.OpenSetup, MaintenanceAccess.Evaluate(actionId).Allowed);
            Assert.NotNull(captured);
            Assert.Equal(actionId, captured.ActionId);
            Assert.Equal(PermissionMode.Administrator, captured.RequiredPermission);
            Assert.Equal("application", captured.ResourceId);
        }
        finally { AccessControl.Policy = previous; }
    }

    private sealed class TestPolicy(Func<AccessRequest, AccessDecision> evaluate) : IAccessPolicy
    {
        public AccessDecision Evaluate(AccessRequest request) => evaluate(request);
    }
}
