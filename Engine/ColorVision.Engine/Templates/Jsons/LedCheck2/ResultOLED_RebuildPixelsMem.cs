#pragma warning disable CA1707,CA1725,CS8601,CS8602

using ColorVision.Engine.Templates.POI.AlgorithmImp;
using ColorVision.Engine.Services;
using OpenCvSharp;
using OpenCvSharp.WpfExtensions;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Windows.Controls;
using System.Windows.Data;

namespace ColorVision.Engine.Templates.Jsons.LedCheck2
{
    public class Compliance_Math: IResultHandleBase
    {
        public override List<ViewResultAlgType> CanHandle { get; } = new List<ViewResultAlgType>() { ViewResultAlgType.Compliance_Math };

        public override void Handle(ViewResultContext ctx, ViewResultAlg result)
        {
            string? outputPath = result.ResultImagFile;
            if (!File.Exists(outputPath))
                throw new FileNotFoundException($"合规计算结果 {result.Id} 的输出图像不可用。", outputPath);

            if (!ctx.ImageView.TryOpenImage(outputPath))
                throw new NotSupportedException($"合规计算结果 {result.Id} 的输出图像格式不受支持。");
        }
    }



    public class ResultOLED_RebuildPixelsMem : IResultHandleBase
    {
        public override List<ViewResultAlgType> CanHandle { get; } = new List<ViewResultAlgType>() { ViewResultAlgType.OLED_FindDotsArrayMem_File, ViewResultAlgType.OLED_FindDotsArrayMem, ViewResultAlgType.OLED_RebuildPixelsMem , ViewResultAlgType.OLED_FindDotsArrayByCornerPts_File, ViewResultAlgType.OLED_FindDotsArrayOutFile };


        public override void Load(ViewResultContext ctx, ViewResultAlg result)
        {
            if (result.ViewResults != null) return;

            var files = result.ReadPersistedDetails(AlgResultPoiCieFileDao.Instance);
            result.ViewResults = new ObservableCollection<IViewResult>(files);
            if (result.ResultType != ViewResultAlgType.OLED_FindDotsArrayOutFile &&
                files.Count == 1 && files[0].FileUrl is { Length: > 0 } path && !path.Contains("Y.tif"))
            {
                result.FilePath = path;
                result.AlgResultMasterModel.ImgFile = path;
            }
        }
         
        public override void Handle(ViewResultContext ctx, ViewResultAlg result)
        {
            if (result.ResultType == ViewResultAlgType.OLED_FindDotsArrayOutFile)
            {
                OpenOutputFilePreview(ctx, result);
            }
            else
            {
                var AlgResultPoiCieFileModel = result.ViewResults.OfType<AlgResultPoiCieFileModel>().FirstOrDefault();
                if (AlgResultPoiCieFileModel != null && AlgResultPoiCieFileModel.FileUrl != null)
                {
                    string originalPath = AlgResultPoiCieFileModel.FileUrl;

                    if (originalPath.Contains("Y.tif"))
                    {
                        // 1. 读取图像 (使用 AnyDepth 确保能读取 16位 TIF, 使用 Grayscale 确保按灰度读取)
                        using (Mat src = Cv2.ImRead(originalPath, ImreadModes.Unchanged))
                        using (Mat dst8Bit = new Mat())
                        {
                            if (!src.Empty())
                            {
                                if (src.Depth() == MatType.CV_32F || src.Depth() == MatType.CV_16U || src.Depth() == MatType.CV_16S)
                                {
                                    src.ConvertTo(dst8Bit, MatType.CV_8U, 1.0 / 256.0);
                                }
                                else
                                {
                                    src.ConvertTo(dst8Bit, MatType.CV_8U);
                                }
                                ctx.ImageView.Config.FilePath = originalPath;
                                ctx.ImageView.SetImageSource(dst8Bit.ToWriteableBitmap());
                                ctx.ImageView.UpdateZoomAndScale();
                            }
                        }
                    }
                    else
                    {
                        ctx.ImageView.OpenImage(originalPath);
                        result.FilePath = originalPath;
                    }
                }
                else
                {
                    OpenSourceImage(ctx, result);
                }
            }




            List<string> header = new() { "FileUrl", "FileName"};
            if (ctx.ListView.View is GridView gridView)
            {
                ctx.LeftGridViewColumnVisibilitys.Clear();
                gridView.Columns.Clear();
                foreach (var h in header)
                    gridView.Columns.Add(new GridViewColumn() { Header = h, DisplayMemberBinding = new Binding(h) });

                ctx.ListView.ItemsSource = result.ViewResults.OfType<AlgResultPoiCieFileModel>().ToList();
            }

        }

        private static void OpenOutputFilePreview(ViewResultContext context, ViewResultAlg result)
        {
            var candidates = result.ViewResults.OfType<AlgResultPoiCieFileModel>().OrderBy(detail => detail.Id)
                .Select(detail => detail.FileUrl).Append(result.ResultImagFile).Append(result.FilePath);
            foreach (string? path in candidates)
            {
                if (File.Exists(path) && context.ImageView.TryOpenImage(path)) return;
            }
            context.ImageView.Clear();
        }


    }
}
