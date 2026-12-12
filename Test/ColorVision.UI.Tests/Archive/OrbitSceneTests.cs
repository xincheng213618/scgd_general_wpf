using ColorVision.Archive.Orbit;
using System.Windows.Media;

namespace ColorVision.UI.Tests.Archive;

public sealed class OrbitSceneTests
{
    [Fact]
    public void PausedArtworkRendersFirstPaletteAndReplacesLayersOnThemeChange()
    {
        StaTest.Run(() =>
        {
            var scene = new OrbitScene();
            Assert.True(scene.MotionEnabled);
            Assert.True(scene.IsDark);
            scene.MotionEnabled = false;
            scene.IsDark = false;
            Assert.Equal(0, VisualTreeHelper.GetChildrenCount(scene));
            OpticalSceneAssert.StaticFrame(scene, "#F4F5F7");
            scene.IsDark = true;
            OpticalSceneAssert.StaticFrame(scene, "#080E19");
        });
    }
}
