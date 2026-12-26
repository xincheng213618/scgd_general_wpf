using ColorVision.UI.ServiceHost;

namespace ColorVision.UI.Tests
{
    public sealed class ApplicationUpdatePrivilegeBrokerTests
    {
        [Fact]
        public void RejectedServiceRequestUsesUac()
        {
            bool result = ApplicationUpdatePrivilegeBroker.TryPrepareApplicationDirectory(
                () => Task.FromResult(new ServiceHostResponse { Success = false, Message = "unsupported" }));

            Assert.False(result);
        }
    }
}
