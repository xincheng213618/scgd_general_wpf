using ColorVision.ImageEditor.Algorithms;
using ColorVision.Algorithms;
using ColorVision.Core;
using ColorVision.ImageEditor.Draw;
using ColorVision.UI;
using log4net;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Calculate
{
    public class ArtculationConfig
    {
               /// <summary>
        /// 焦点算法
        /// </summary>
        public FocusAlgorithm FocusAlgorithm { get; set; } = FocusAlgorithm.VarianceOfLaplacian;
    }

    /// <summary>
    /// DVRectangle 右键菜单：执行裁剪操作
    /// 模仿 DVLineDVContextMenu 的结构。
    /// </summary>
    public class DVRectangleDVContextMenu : IDVContextMenu
    {
        public AlgorithmInteractiveGroupPresentation AnalysisGroup => AlgorithmMenuGroups.ImageQuality;

        private readonly ImageProcessingContext _imageContext;

        public DVRectangleDVContextMenu(ImageProcessingContext imageContext)
        {
            _imageContext = imageContext;
        }

        public Type ContextType => typeof(IRectangle);

        public IEnumerable<MenuItem> GetContextMenuItems(object obj)
        {
            List<MenuItem> menuItems = new();
            if (obj is not IRectangle dvRectangle) return menuItems;

            using ImageFrameLease? currentLease = _imageContext.AcquireImageFrame();
            if (currentLease == null) return menuItems;
            HImage hImage = currentLease.Image;

            // 图像尺寸
            int imgWidth = hImage.cols;
            int imgHeight = hImage.rows;

            // 用户绘制的矩形
            int x = (int)Math.Round(dvRectangle.Rect.X);
            int y = (int)Math.Round(dvRectangle.Rect.Y);
            int w = (int)Math.Round(dvRectangle.Rect.Width);
            int h = (int)Math.Round(dvRectangle.Rect.Height);

            // 先保证宽高为正
            if (w <= 0 || h <= 0)
            {
                return menuItems;
            }

            // 与图像交集：裁剪到 [0, imgWidth/Height)
            int x2 = x + w;
            int y2 = y + h;

            int roiX = Math.Max(0, x);
            int roiY = Math.Max(0, y);
            int roiX2 = Math.Min(imgWidth, x2);
            int roiY2 = Math.Min(imgHeight, y2);

            int roiW = roiX2 - roiX;
            int roiH = roiY2 - roiY;

            // 如果没有交集或太小，则直接提示
            if (roiW <= 0 || roiH <= 0)
            {
                return menuItems;
            }

            var cropSave = new MenuItem { Header = Properties.Resources.Artculation_MenuHeader };
            cropSave.Click += (s, e) =>
            {
                var sharpnessConfig = LocalAlgorithmPreferences.Current.Create<ArtculationConfig>();
                PropertyEditorWindow propertyEditorWindow = new PropertyEditorWindow(sharpnessConfig)
                {
                    Title = Properties.Resources.Artculation_ParamSettings,
                    Owner = Application.Current.GetActiveWindow(),
                    WindowStartupLocation = WindowStartupLocation.CenterOwner
                };
                bool submitted = false;
                propertyEditorWindow.Submitted += (_, _) => submitted = true;
                propertyEditorWindow.ShowDialog();
                if (!submitted) return;

                ImageFrameLease? lease = _imageContext.AcquireImageFrame();
                if (lease == null) return;

                HImage image = lease.Image;
                int currentRoiX = Math.Max(0, x);
                int currentRoiY = Math.Max(0, y);
                int currentRoiX2 = Math.Min(image.cols, x + w);
                int currentRoiY2 = Math.Min(image.rows, y + h);
                int currentRoiW = currentRoiX2 - currentRoiX;
                int currentRoiH = currentRoiY2 - currentRoiY;
                if (currentRoiW <= 0 || currentRoiH <= 0)
                {
                    lease.Dispose();
                    return;
                }

                LocalAlgorithmPreferences.Current.Commit(sharpnessConfig);
                long revision = lease.Revision;
                _ = Task.Run(() =>
                {
                    double articulation;
                    using (lease)
                    {
                        articulation = OpenCVMediaHelper.M_CalArtculation(
                            lease.Image,
                            sharpnessConfig.FocusAlgorithm,
                            new RoiRect(currentRoiX, currentRoiY, currentRoiW, currentRoiH));
                    }

                    Application.Current.Dispatcher.BeginInvoke(() =>
                    {
                        if (!_imageContext.IsCurrentImageRevision(revision))
                        {
                            return;
                        }

                        MessageBox.Show(
                            $"{Properties.Resources.Artculation_ResultMsg} {articulation}",
                            Properties.Resources.Artculation_ResultTitle,
                            MessageBoxButton.OK,
                            MessageBoxImage.Information);
                    });
                });
            };
            menuItems.Add(cropSave);
            return menuItems;
        }
    }


    /// <summary>
    /// 边缘清晰度评估
    /// </summary>
    public class ArtculationEditorTool
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(ArtculationEditorTool));

        private readonly ImageProcessingContext _image;

        public ArtculationEditorTool(ImageProcessingContext image)
        {
            _image = image;
        }

        public void Execute()
        {
            var sharpnessConfig = LocalAlgorithmPreferences.Current.Create<ArtculationConfig>();
            PropertyEditorWindow propertyEditorWindow = new PropertyEditorWindow(sharpnessConfig)
            {
                Title = Properties.Resources.Artculation_ParamSettings,
                Owner = Application.Current.GetActiveWindow(),
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            bool submitted = false;
            propertyEditorWindow.Submitted += (_, _) => submitted = true;
            propertyEditorWindow.ShowDialog();
            if (!submitted) return;

            _ = ExecuteAsync(sharpnessConfig, null);
        }

        internal async Task ExecuteAsync(ArtculationConfig config, AnalysisWorkbenchReport? report)
        {
            ImageFrameLease? lease = _image.AcquireImageFrame();
            if (lease == null) return;
            long revision = lease.Revision;
            LocalAlgorithmPreferences.Current.Commit(config);
            var algorithm = config.FocusAlgorithm;
            try
            {
                double value = await Task.Run(() =>
                {
                    using (lease) return OpenCVMediaHelper.M_CalArtculation(lease.Image, algorithm, new RoiRect());
                });
                if (!_image.IsCurrentImageRevision(revision)) return;
                string text = $"{Properties.Resources.Artculation_ResultMsg} {value}";
                if (report != null) report(text, false, metrics: [new(algorithm.ToString(), value)]);
                else MessageBox.Show(text, Properties.Resources.Artculation_ResultTitle, MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception error)
            {
                if (!_image.IsCurrentImageRevision(revision)) return;
                if (report != null) report(error.Message, true);
                else MessageBox.Show(error.Message, Properties.Resources.Artculation_ResultTitle, MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }
}

