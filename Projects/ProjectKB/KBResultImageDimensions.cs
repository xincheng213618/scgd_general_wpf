using ColorVision.Database;
using ColorVision.Engine;
using ColorVision.Engine.Services;
using SqlSugar;
using System.IO;
using System.Windows.Media.Imaging;

namespace ProjectKB;

internal static class KBResultImageDimensions
{
    public static bool TryPopulate(KBItemMaster result, Func<int, IReadOnlyList<MeasureResultImgModel>>? readMeasureResults = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (ResultImageDimensions.IsValid(result.ImageWidth, result.ImageHeight))
            return false;

        bool found = TryReadFromFile(result.ResultImagFile, out int width, out int height)
            || TryReadFromMeasureResults(result, out width, out height, readMeasureResults);
        if (!found)
            return false;

        result.ImageWidth = width;
        result.ImageHeight = height;
        return true;
    }

    public static bool TryReadFromFile(string? filePath, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return false;

        try
        {
            using FileStream stream = new(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            BitmapDecoder decoder = BitmapDecoder.Create(
                stream,
                BitmapCreateOptions.DelayCreation | BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.None);
            if (decoder.Frames.Count == 0)
                return false;

            BitmapFrame frame = decoder.Frames[0];
            width = frame.PixelWidth;
            height = frame.PixelHeight;
            return ResultImageDimensions.IsValid(width, height);
        }
        catch
        {
            width = 0;
            height = 0;
            return false;
        }
    }

    public static bool TryReadFromMeasureResults(KBItemMaster result, out int width, out int height,
        Func<int, IReadOnlyList<MeasureResultImgModel>>? readMeasureResults = null, Func<SqlSugarClient>? openHistoricalDatabase = null)
    {
        width = 0;
        height = 0;
        if (result.BatchId <= 0)
            return false;

        try
        {
            // An explicit reader owns the source database even when its results are empty.
            IReadOnlyList<MeasureResultImgModel> images = readMeasureResults == null
                ? ReadHistoricalImages(result, openHistoricalDatabase)
                : readMeasureResults(result.BatchId);
            MeasureResultImgModel? exact = images.FirstOrDefault(item => PathsEqual(item.FileUrl, result.ResultImagFile));
            if (exact != null && ResultImageDimensions.TryReadFrameInfo(exact.ImgFrameInfo, out width, out height))
                return true;

            (int Width, int Height)[] sizes = images
                .Select(item => ResultImageDimensions.TryReadFrameInfo(item.ImgFrameInfo, out int itemWidth, out int itemHeight)
                    ? (Width: itemWidth, Height: itemHeight)
                    : (Width: 0, Height: 0))
                .Where(size => size.Width > 0 && size.Height > 0)
                .Distinct()
                .ToArray();

            if (sizes.Length != 1)
                return false;

            width = sizes[0].Width;
            height = sizes[0].Height;
            return true;
        }
        catch
        {
            width = 0;
            height = 0;
            return false;
        }
    }

    private static IReadOnlyList<MeasureResultImgModel> ReadHistoricalImages(KBItemMaster result, Func<SqlSugarClient>? openDatabase)
    {
        if (string.IsNullOrWhiteSpace(result.Code) || (openDatabase == null && !MySqlControl.GetInstance().IsConnect))
            return [];

        var source = new KBFlowResultSource(openDatabase ?? MySqlControl.CreateDbClient, result.BatchId, result.Code);
        return source.GetImages(result.BatchId);
    }

    private static bool PathsEqual(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            return false;

        try
        {
            return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);
        }
    }
}
