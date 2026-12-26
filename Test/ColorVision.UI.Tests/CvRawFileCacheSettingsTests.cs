using ColorVision.Engine.Media;
using ColorVision.Engine.Services.Caches;
using ColorVision.Engine.Services.Devices.Camera.Local;
using System.IO;
using System.Runtime.InteropServices;

namespace ColorVision.UI.Tests;

public sealed class CvRawFileCacheSettingsTests
{
    [Fact]
    public void CameraCacheDefaultsOnAndDisablingRetiresIdleAndReturnedBuffersAcrossExistingAndNewPools()
    {
        string root = Path.Combine(Path.GetTempPath(), $"camera-cache-settings-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, "config.json");
        IConfigService previous = ConfigService.Instance;
        bool previousEnabled = LocalCameraRawBufferPool.IsCacheEnabled;
        TestEnvironment.SetConfig(new ConfigHandler { ConfigFilePath = path });
        try
        {
            Assert.True(CameraRawBufferCacheConfig.Current.IsEnabled);
            LocalCameraRawBufferPool.IsCacheEnabled = false;
            new CameraRawBufferCacheInitializer().InitializeAsync().GetAwaiter().GetResult();
            Assert.True(LocalCameraRawBufferPool.IsCacheEnabled);
            using var existingPool = new LocalCameraRawBufferPool();
            using (var frame = LocalFlowFrame.Allocate(new LocalFrameMetadata(), 64, 0, existingPool)) { }
            Assert.Equal(64, existingPool.IdleBytes);
            using var newPool = new LocalCameraRawBufferPool();
            using var borrowed = LocalFlowFrame.Allocate(new LocalFrameMetadata(), 64, 0, existingPool);
            using var lease = borrowed.Acquire();
            Marshal.WriteByte(lease.RawPointer, 63, 37);
            borrowed.Dispose();
            using (var idle = LocalFlowFrame.Allocate(new LocalFrameMetadata(), 64, 0, existingPool)) { }
            using (var idle = LocalFlowFrame.Allocate(new LocalFrameMetadata(), 128, 0, newPool)) { }
            Assert.Equal(64, existingPool.IdleBytes);
            Assert.Equal(128, newPool.IdleBytes);

            new CameraRawBufferCacheModule().SetEnabled(false);
            Assert.False(ReadSavedCameraSetting(path));
            Assert.False(LocalCameraRawBufferPool.IsCacheEnabled);
            Assert.Equal(0, existingPool.IdleBytes);
            Assert.Equal(0, newPool.IdleBytes);
            Assert.Equal(37, Marshal.ReadByte(lease.RawPointer, 63));
            lease.Dispose();
            Assert.Equal(0, existingPool.IdleBytes);
            using (var frame = LocalFlowFrame.Allocate(new LocalFrameMetadata(), 128, 0, newPool)) { }
            Assert.Equal(0, newPool.IdleBytes);

            foreach (bool enabled in new[] { false, true })
            {
                CameraRawBufferCacheConfig.Current.IsEnabled = enabled;
                CameraRawBufferCacheConfig.SaveCurrent();
                LocalCameraRawBufferPool.IsCacheEnabled = !enabled;
                ConfigHandler restarted = new() { ConfigFilePath = path };
                restarted.LoadConfigs();
                TestEnvironment.SetConfig(restarted);
                new CameraRawBufferCacheInitializer().InitializeAsync().GetAwaiter().GetResult();
                Assert.Equal(enabled, CameraRawBufferCacheConfig.Current.IsEnabled);
                Assert.Equal(enabled, LocalCameraRawBufferPool.IsCacheEnabled);
            }
        }
        finally
        {
            TestEnvironment.SetConfig(previous);
            LocalCameraRawBufferPool.IsCacheEnabled = previousEnabled;
            foreach (string file in Directory.EnumerateFiles(root)) File.Delete(file);
            Directory.Delete(root);
        }
    }

    private static bool ReadSavedCameraSetting(string path)
        => Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(path))[typeof(CameraRawBufferCacheConfig).FullName!]![nameof(CameraRawBufferCacheConfig.IsEnabled)]!.ToObject<bool>();
}
