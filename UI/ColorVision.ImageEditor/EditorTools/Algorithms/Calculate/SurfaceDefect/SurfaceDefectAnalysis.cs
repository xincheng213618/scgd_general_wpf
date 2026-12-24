using ColorVision.Core;
using Newtonsoft.Json;
using System;
using LocalizedText = global::ColorVision.ImageEditor.DisplayText;

namespace ColorVision.ImageEditor.EditorTools.Algorithms.Calculate.SurfaceDefect
{
    internal static class SurfaceDefectAnalysis
    {
        internal static string BuildHeaderSummary(SurfaceDefectNativeResult result)
        {
            var summary = result.Summary;
            return summary == null ? LocalizedText.Format($"缺陷 {result.Count}")
                : LocalizedText.Format($"缺陷 {summary.DefectCount} · 暗 {summary.DarkCount} · 亮 {summary.BrightCount} · 最大严重度 {summary.MaxSeverity:F4} · 等级 {summary.Grade}");
        }

        internal static SurfaceDefectNativeResult RunNative(HImage image, RoiRect roi, string configJson)
        {
            IntPtr resultPtr = IntPtr.Zero;
            try
            {
                int length = OpenCVMediaHelper.M_DetectSurfaceDefects(image, roi, configJson, out resultPtr);
                if (length <= 0 || resultPtr == IntPtr.Zero)
                {
                    throw new InvalidOperationException(LocalizedText.Format($"表面缺陷/Mura 检测失败，返回码: {length}。{DescribeReturnCode(length)}"));
                }

                IntPtr ownedResult = resultPtr;
                resultPtr = IntPtr.Zero;
                string json = OpenCVMediaHelper.PtrToStringAnsiAndFree(ownedResult);
                SurfaceDefectNativeResult? result = JsonConvert.DeserializeObject<SurfaceDefectNativeResult>(json);
                if (result == null)
                {
                    throw new InvalidOperationException(LocalizedText.Get("表面缺陷/Mura 检测结果解析失败。"));
                }

                result.RawJson = json;
                return result;
            }
            finally
            {
                if (resultPtr != IntPtr.Zero)
                {
                    _ = OpenCVMediaHelper.FreeResult(resultPtr);
                }
            }
        }

        private static string DescribeReturnCode(int code) => code switch
        {
            -1 => LocalizedText.Get("参数或图像无效。"),
            -4 => LocalizedText.Get("配置 JSON 无效。"),
            -5 => LocalizedText.Get("OpenCV 计算异常。"),
            -6 => LocalizedText.Get("native 标准异常。"),
            -7 => LocalizedText.Get("native 未知异常。"),
            _ => LocalizedText.Get("请检查图像、ROI 和参数设置。")
        };
    }
}
