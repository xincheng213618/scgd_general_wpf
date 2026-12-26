using ColorVision.Common.Utilities;
using ColorVision.Engine.Media;
using ColorVision.ImageEditor;
using ColorVision.Themes;
using ColorVision.UI;
using ColorVision.UI.Shell;
using System;
using System.ComponentModel;
using System.Drawing.Imaging;
using System.IO;
using System.Threading.Tasks;
using System.Windows;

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
                Window window = new() { Title = filePath, Content = imageView };
                if (owner != null && !ReferenceEquals(owner, window))
                    window.Owner = owner;

                imageView.ImageShow.ImageInitialized += (s, e) => UpdateTitle();
                UpdateTitle();
                void UpdateTitle()
                {
                    if (imageView.ImageShow.Source is { } source)
                        window.Title = $"{imageView.Config.FilePath} - {source.Width}x{source.Height} {imageView.Config.GetProperties<int>("Channel")}";
                }
                window.Closed += (_, _) => imageView.Dispose();
                window.ApplyCaption();
                window.Show();
                _ = ObserveFirstOpenAsync(window, imageView, filePath);
                return new FileOpenRouteResult(true, true);
            }
            catch (Exception ex)
            {
                imageView?.Dispose();
                return new FileOpenRouteResult(true, false, $"打开图像文件失败：{ex.Message}");
            }
        }

        private static async Task ObserveFirstOpenAsync(Window window, ImageView view, string path)
        {
            Task opening = view.ImageOpenCompletion;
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
