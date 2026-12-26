using ColorVision.Engine;
using ColorVision.Engine.Services.PhyCameras;
using ColorVision.UI.ServiceHost;

namespace ColorVision.UI.Tests;

public sealed class PhysicalCameraCreationBatchTests
{
    [Fact]
    public async Task BatchOfNewCamerasRestartsRegistryOnlyOnceWithoutWaitingForUserInput()
    {
        List<string> restartedServices = [];
        PhysicalCameraCreationBatch batch = new(name =>
        {
            restartedServices.Add(name);
            return Task.FromResult(new ServiceHostResponse { Success = true });
        });
        batch.RecordSaved(true, new SysResourceModel { Id = 1, Code = "camera-1" }, 1);
        batch.RecordSaved(true, new SysResourceModel { Id = 2, Code = "camera-2" }, 1);
        batch.RecordSaved(true, new SysResourceModel { Id = 1, Code = "CAMERA-1" }, 1);

        Task<bool> activation = batch.ActivateAsync();

        Assert.True(await activation);
        Assert.Same(activation, batch.ActivateAsync());
        Assert.Equal(["RegistrationCenterService"], restartedServices);
    }
}
