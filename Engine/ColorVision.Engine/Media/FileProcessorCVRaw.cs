using ColorVision.Common.Utilities;
using ColorVision.Engine.Media;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Settings;
using ColorVision.Themes;
using ColorVision.UI;
using ColorVision.UI.Shell;
using System;
using System.ComponentModel;
using System.Drawing.Imaging;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace ColorVision.Engine.Impl.SolutionImpl
{
    [FileExtension(".cvraw|.cvcie")]
    public class CVRawStandaloneFileProcessor : IFileOpenActionProcessor
    {
        public int Order => 1;

        public FileOpenRouteResult OpenFile(string filePath)
        {
            ImageView? imageView = null;
            try
            {
                Application application = Application.Current
                    ?? throw new InvalidOperationException("The WPF application is not initialized.");
                Window? owner = application.GetActiveWindow();
                imageView = ImageView.CreateForFile(filePath);
                Task firstOpen = imageView.ImageOpenCompletion;
                Window window = new() { Title = filePath, Content = imageView };
                if (owner != null && !ReferenceEquals(owner, window))
                    window.Owner = owner;

                BindEditor(window, imageView);
                window.ApplyCaption();
                window.Show();
                _ = ObserveFirstOpenAsync(window, imageView, filePath, firstOpen);
                return new FileOpenRouteResult(true, true);
            }
            catch (Exception ex)
            {
                imageView?.Dispose();
                return new FileOpenRouteResult(true, false, $"打开图像文件失败：{ex.Message}");
            }
        }

        /// <summary>The standalone process can present pixels before the shared editor and theme are initialized.</summary>
        public static async Task OpenAtStartupAsync(string path, Func<Task> prepareEditor, Action imagePresented)
        {
            using var lifetime = new CancellationTokenSource();
            // The first layout only needs a black canvas. Defer the system theme and its
            // default window template until the full editor takes over.
            var canvas = new FrameworkElementFactory(typeof(Border));
            canvas.SetValue(Border.BackgroundProperty, Brushes.Black);
            canvas.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
            Window window = new()
            {
                Title = path,
                OverridesDefaultStyle = true,
                Template = new ControlTemplate(typeof(Window)) { VisualTree = canvas }
            };
            void Closed(object? sender, EventArgs args) => lifetime.Cancel();
            var reading = CVRawOpen.PrepareFirstRawAsync(path, lifetime.Token);
            window.Closed += Closed;
            try
            {
                window.Show();
                CalibratedImageCapability.FirstRawFrame? frame = null;
                try { frame = await reading; }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException or OverflowException)
                {
                    // The normal opener owns error reporting and remains usable for a second file.
                }
                if (lifetime.IsCancellationRequested) return;
                Zoombox? preview = null;
                if (frame != null)
                {
                    var image = new Image { Source = frame.Display };
                    RenderOptions.SetBitmapScalingMode(image, DefaultBitmapScalingConfig.Current.DefaultBitmapScalingMode);
                    window.Title = $"{path} - {frame.Display.PixelWidth}x{frame.Display.PixelHeight} {frame.File.Channels}";
                    window.Content = preview = new Zoombox { Child = image };
                    preview.ZoomUniform();
                    await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                    if (lifetime.IsCancellationRequested) return;
                    imagePresented();
                }

                await prepareEditor();
                if (lifetime.IsCancellationRequested) return;
                window.ApplyCaption();
                var view = frame == null ? ImageView.CreateForFile(path) : ImageView.CreateForFile(path, frame.Attach);
                Task firstOpen = view.ImageOpenCompletion;
                BindEditor(window, view);
                if (preview == null) ShowEditor();
                await ObserveFirstOpenAsync(window, view, path, firstOpen);
                if (lifetime.IsCancellationRequested) return;
                if (preview != null)
                {
                    if (ReferenceEquals(view.ImageShow.Source, frame!.Display))
                        view.Zoombox1.ContentMatrix = preview.ContentMatrix;
                    ShowEditor();
                }
                if (preview == null && view.ImageShow.HasImage)
                {
                    await Dispatcher.Yield(DispatcherPriority.Loaded);
                    if (!lifetime.IsCancellationRequested) imagePresented();
                }

                void ShowEditor()
                {
                    window.Content = view;
                    window.ClearValue(Control.TemplateProperty);
                    window.ClearValue(FrameworkElement.OverridesDefaultStyleProperty);
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            finally
            {
                window.Closed -= Closed;
                // A failed Show can leave the file read in progress.
                lifetime.Cancel();
                await ((Task)reading).ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
                if (reading.IsCompletedSuccessfully) reading.Result?.Dispose();
            }
        }

        private static void BindEditor(Window window, ImageView view)
        {
            view.ImageShow.ImageInitialized += (s, e) => UpdateTitle();
            UpdateTitle();
            void UpdateTitle()
            {
                if (view.ImageShow.Source is { } source)
                    window.Title = $"{view.Config.FilePath} - {source.Width}x{source.Height} {view.Config.GetProperties<int>("Channel")}";
            }
            window.Closed += (_, _) => view.Dispose();
        }

        // Attaching or showing a view can synchronously open another file. Observe the request captured before either step.
        private static async Task ObserveFirstOpenAsync(Window window, ImageView view, string path, Task opening)
        {
            try { await opening; }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                // A failed first decode leaves the viewer available to open a different image.
                if (window.IsLoaded && ReferenceEquals(opening, view.ImageOpenCompletion))
                    window.Title = $"{EngineLocalization.Get("打开图像文件失败")} · {error.Message} — {path}";
            }
        }
    }

    [FileExtension(".cvraw|.cvcie")]
    public class CVRawFileExporter : IFileExporter
    {
        public int Order => 1;

        public FileExportResult Export(string filePath)
        {
            var parser = ArgumentParser.GetInstance();
            parser.AddArgument("mx", false, "mx");
            parser.AddArgument("type", false, "t");
            parser.AddArgument("output", false, "o");

            parser.Parse();

            var vie = new VExportCIE(filePath);

            string type = parser.GetValue("type");
            if (type != null)
            {
                vie.ExportImageFormat = type switch
                {
                    "tif" => ImageFormat.Tiff,
                    "png" => ImageFormat.Png,
                    "jpg" => ImageFormat.Jpeg,
                    _ => ImageFormat.Tiff,
                };
            }
            string mxs = parser.GetValue("mx");
            if (int.TryParse(mxs, out int mx))
            {
                vie.Compression = mx;
            }
            string output = parser.GetValue("output");
            if (!string.IsNullOrWhiteSpace(output))
            {
                vie.SavePath = output;
            }
            else
            {
                vie.SavePath = Path.GetDirectoryName(filePath) ?? string.Empty;
            }

            if (parser.GetFlag("quiet")) VExportCIE.SaveToTifOrThrow(vie);
            else new ExportCVCIE(vie).Show();
            return new FileExportResult(true, true);
        }
    }


}
