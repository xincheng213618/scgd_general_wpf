using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Abstractions;
using ColorVision.ImageEditor.Tif;
using ColorVision.ImageEditor.Tooling;
using System.ComponentModel;

namespace ColorVision.UI.Tests;

[Collection(AssemblyDiscoveryCollection.CollectionName)]
public sealed class ImageExtensionDiscoveryTests
{
    [Fact]
    public void BuiltInWinsCaseInsensitiveCollisionWithoutDroppingUniqueFormatsOrSharingContexts()
    {
        WpfTestHost.Invoke(() =>
        {
            using var first = CalibratedRawDisplayTests.CreateView();
            using var second = CalibratedRawDisplayTests.CreateView();
            Type[] types = [typeof(ExtraFormat<int>), typeof(CommonImageOpen), typeof(ExtraFormat<int>)];
            ExtraFormat<int>.Created = 0;

            var left = ImageOpenRegistry.Create(types, first.EditorContext);
            var right = ImageOpenRegistry.Create(types, second.EditorContext);

            Assert.Equal(2, ExtraFormat<int>.Created);
            Assert.IsType<CommonImageOpen>(left[".PNG"]);
            Assert.NotSame(left[".png"], left[".jpg"]);
            Assert.NotSame(left[".png"], right[".png"]);
            Assert.Same(first.EditorContext, Assert.IsType<ExtraFormat<int>>(left[".EXTRA"]).Context);
            Assert.Same(second.EditorContext, Assert.IsType<ExtraFormat<int>>(right[".extra"]).Context);
            Assert.DoesNotContain("", left.Keys);
            Assert.DoesNotContain(".bad/path", left.Keys);
        });
    }

    [Fact]
    public void AFailedConstructorFallsBackOnlyForItsOwnExtensions()
    {
        WpfTestHost.Invoke(() =>
        {
            using var view = CalibratedRawDisplayTests.CreateView();
            var openers = ImageOpenRegistry.Create(
                [typeof(Broken<int>), typeof(ExtraFormat<string>), typeof(ExtraFormat<long>)], view.EditorContext);
            Assert.IsType<ExtraFormat<string>>(openers[".extra"]);
            Assert.IsType<ExtraFormat<string>>(openers[".png"]);
            Assert.DoesNotContain(".broken", openers.Keys);
        });
    }

    // Only closed types are passed to the registry. Other tests never discover these open generics.
    [FileExtension(".PNG|.extra| .EXTRA ||.bad/path")]
    private sealed class ExtraFormat<T> : IImageOpen
    {
        internal static int Created { get; set; }
        internal EditorContext Context { get; }
        public ExtraFormat(EditorContext context)
        {
            Context = context;
            Created++;
        }
        public void OpenImage(EditorContext context, string? filePath) { }
    }

    [FileExtension(".extra|.broken")]
    private sealed class Broken<T> : IImageOpen
    {
        public Broken(EditorContext context) => throw new InvalidOperationException("synthetic");
        public void OpenImage(EditorContext context, string? filePath) { }
    }
}
