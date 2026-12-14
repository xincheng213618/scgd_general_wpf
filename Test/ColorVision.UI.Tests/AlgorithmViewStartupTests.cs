using ColorVision.Engine.Services.Devices.Algorithm.Views;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.Themes;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.UI.Tests;

public sealed class AlgorithmViewStartupTests
{
    [Fact]
    public async Task DeferredShellSharesRuntimePreparationWithoutCreatingAnEditorUntilFirstUse()
    {
        await WpfTestHost.Invoke(async () =>
        {
            var previous = ConfigService.Instance;
            List<ResourceDictionary> dictionaries = [];
            try
            {
                TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
                using var closed = new AlgorithmView(null, deferInitialization: true);
                var preparation = Assert.IsType<Lazy<Task>>(typeof(AlgorithmView)
                    .GetField("RuntimePreparation", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null));
                Assert.True(preparation.IsValueCreated);
                Task pending = preparation.Value;
                closed.Dispose();

                using var restored = new AlgorithmView(null, deferInitialization: true);
                IActiveDocumentStatusProvider status = restored;
                Assert.Empty(status.GetActiveStatusBarItems());
                object? changeSender = null;
                status.StatusBarItemsChanged += (sender, _) => changeSender = sender;
                Assert.Same(pending, preparation.Value);
                var readers = Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => ImageAlgorithmPlatform.Runtime)));
                Assert.Null(restored.ImageView);
                foreach (string uri in ThemeManager.ResourceDictionaryWhite.Concat(ThemeManager.ResourceDictionaryBase))
                {
                    var dictionary = new ResourceDictionary { Source = new Uri(uri, UriKind.RelativeOrAbsolute) };
                    dictionaries.Add(dictionary);
                    Application.Current.Resources.MergedDictionaries.Add(dictionary);
                }

                restored.EnsureInitialized();
                await Task.WhenAll(readers, pending).WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Null(closed.ImageView);
                var editor = Assert.IsType<ImageView>(restored.ImageView);
                Assert.All(await readers, runtime => Assert.Same(runtime, editor.EditorContext.ProcessingContext.AlgorithmRuntime));
                var bitmap = new WriteableBitmap(2, 2, 96, 96, PixelFormats.Gray8, null);
                editor.SetImageSource(bitmap, enableEditorImageServices: false, configureDefaultLayerController: false);
                restored.EnsureInitialized();
                Assert.Same(editor, restored.ImageView);
                Assert.Same(bitmap, editor.ViewBitmapSource);
                Assert.Same(restored, changeSender);
                var item = Assert.Single(status.GetActiveStatusBarItems());
                Assert.Equal("ImageDimensions", item.Id);
                Assert.Same(Assert.Single(editor.GetActiveStatusBarItems()).Source, item.Source);
                changeSender = null;
                editor.Clear();
                Assert.Same(restored, changeSender);
                Assert.Empty(status.GetActiveStatusBarItems());
            }
            finally
            {
                foreach (var dictionary in dictionaries)
                    Application.Current.Resources.MergedDictionaries.Remove(dictionary);
                TestEnvironment.SetConfig(previous);
            }
        });
    }
}
