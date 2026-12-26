using ColorVision.Database;
using ColorVision.Engine.FlowProcessing.Diagnostics;
using ColorVision.Engine.Services.Devices.Camera.Local;
using ColorVision.Engine.Templates.Jsons;
using ColorVision.Engine.Templates.Jsons.KB;
using ColorVision.Engine.Templates.POI;
using FlowEngineLib;
using Newtonsoft.Json;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.Engine.Services.Devices.Algorithm.Local;

// Keep the exact JSON and the layout used to size native buffers together, even if the editor changes the template.
internal sealed record KeyboardTemplate(int Id, string Name, string Json, KeyboardRegion[] Keys)
{
    internal static KeyboardTemplate? Match(CVTemplateParam? requested, MySqlConnectedEndpoint? endpoint, LocalFrameMetadata? image)
    {
        if (requested == null || requested.ID <= 0 && string.IsNullOrWhiteSpace(requested.Name)) return null;
        ModMasterModel[] matches;
        if (endpoint != null)
        {
            using var db = endpoint.CreateDbClient();
            var query = db.Queryable<ModMasterModel>().Where(m => m.Pid == 150 && !m.IsDelete);
            query = requested.ID > 0 ? query.Where(m => m.Id == requested.ID) : query.Where(m => m.Name == requested.Name);
            matches = query.Take(2).ToArray();
        }
        else
        {
            matches = TemplateKB.Params.Select(t => t.Value.TemplateJsonModel)
                .Where(m => !m.IsDelete && (requested.ID > 0 ? m.Id == requested.ID : m.Name == requested.Name)).Take(2).ToArray();
        }
        if (matches.Length != 1 || matches[0] is not { Id: var id, Name: { Length: > 0 } name, JsonVal: { Length: > 0 } json }) return null;
        try { return KeyboardRegion.Parse(json, image) is { } keys ? new(id, name, json, keys) : null; }
        catch (Exception e) when (e is JsonException or FormatException or InvalidCastException or OverflowException or ArgumentException)
        {
            return null;
        }
    }
}

internal sealed class KeyboardCalculation(LocalFlowFrame source, KeyboardTemplate template, KeyboardAlgorithmLibrary library, CancellationToken stop) : IDisposable
{
    private readonly LocalFlowFrameLease image = source.Acquire();
    private LocalFlowFrame? output;
    private KeyboardLayout? layout;
    private LocalPoiResultSet? points;
    private byte[]? annotation;
    internal int Elapsed { get; private set; }
    internal ServiceAlgorithmException? Failure { get; private set; }
    internal string? RawFile => output?.CvRawFilePath;

    internal static bool Supports(LocalFlowFrame frame) => frame.HasRaw && frame.IsRawFlipApplied
        && frame.Metadata is { PrimaryBufferKind: LocalFrameBufferKind.CvRaw, Width: > 0, Height: > 0, SourceBpp: 8 or 16, Channels: 1 or 3 };

    internal void Execute()
    {
        var info = image.Metadata;
        if (!image.IsRawFlipApplied || image.RawPointer == IntPtr.Zero ||
            image.RawLength != checked(info.Width * info.Height * info.Channels * (info.SourceBpp / 8)))
            throw new InvalidDataException("KB 需要方向已确定且连续排列的 RAW 帧。");
        var timer = Stopwatch.StartNew();
        try
        {
            var result = FlowNodeTiming.Run("CalculateKB", () => library.Run(image, template, stop));
            layout = new(template.Keys, result.Counts, template.Name);
            annotation = result.Annotation;
            output = LocalFlowFrame.Allocate(new LocalFrameMetadata
            {
                Width = template.Keys.Length, Height = 2, SourceBpp = info.SourceBpp, Channels = info.Channels,
                Exposure = (float[])info.Exposure.Clone(), Gain = info.Gain, DeviceCode = info.DeviceCode,
                CaptureTime = info.CaptureTime, PrimaryBufferKind = LocalFrameBufferKind.CvRaw
            }, checked(result.Values.Length * (info.SourceBpp / 8)), 0);
            using var samples = output.Acquire();
            byte[] pixels = info.SourceBpp == 16 ? MemoryMarshal.AsBytes(result.Values.AsSpan()).ToArray()
                : Array.ConvertAll(result.Values, sample => checked((byte)sample));
            Marshal.Copy(pixels, 0, samples.RawPointer, pixels.Length);
            points = layout.RawPoints(output, result.Values);
        }
        catch (ServiceAlgorithmException error) { Failure = error; }
        stop.ThrowIfCancellationRequested();
        Elapsed = checked((int)timer.ElapsedMilliseconds);
    }

    internal AlgResultMasterModel Persist(MySqlConnectedEndpoint database, string deviceCode, string? path, int? batchId, int zIndex)
    {
        stop.ThrowIfCancellationRequested();
        var master = new AlgResultMasterModel
        {
            BatchId = batchId, DeviceCode = deviceCode, TId = template.Id, TName = template.Name, Params = template.Json,
            Zindex = zIndex, ImgFileType = ViewResultAlgType.KB_Raw, ImgFile = path, TotalTime = Elapsed, CreateDate = DateTime.Now,
            ResultCode = Failure == null ? 0 : -1, Result = Failure?.Message ?? "ok"
        };
        master.Id = Failure == null ? FlowNodeTiming.Run("SaveKB", () => Save(database, master))
            : AlgResultMasterDao.InsertResult(database, master);
        if (master.Id <= 0) throw new InvalidOperationException("保存 KB 结果未返回有效 ID。");
        return master;
    }

    internal (LocalFlowFrame Frame, KeyboardLayout Layout) TakeOutput()
    {
        var frame = output ?? throw new InvalidOperationException("未获得 KB 结果。");
        output = null;
        return (frame, layout!);
    }

    private int Save(MySqlConnectedEndpoint database, AlgResultMasterModel master)
    {
        string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ColorVision", "Results", "KB");
        Directory.CreateDirectory(directory);
        string stem = Path.Combine(directory, Guid.NewGuid().ToString("N"));
        string png = stem + "_kb.png", raw = stem + "_result.cvraw";
        var info = image.Metadata;
        using var db = database.CreateDbClient();
        bool createdPng = false, writingRaw = false;
        try
        {
            stop.ThrowIfCancellationRequested();
            var bitmap = BitmapSource.Create(info.Width, info.Height, 96, 96, PixelFormats.Bgr24, null, annotation!, checked(info.Width * 3));
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = new FileStream(png, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                createdPng = true;
                encoder.Save(stream);
            }
            stop.ThrowIfCancellationRequested();
            if (File.Exists(raw)) throw new IOException($"KB 结果文件已存在：{raw}");
            writingRaw = true;
            LocalFrameFileService.SaveCapture(output!, raw);
            stop.ThrowIfCancellationRequested();
            master.ResultImagFile = png;
            db.Ado.BeginTran();
            try
            {
                int id = db.Insertable(master).ExecuteReturnIdentity();
                if (id <= 0) throw new InvalidOperationException("KB 结果主表写入失败。");
                var image = new DetailImageEntity
                {
                    PId = id, OrderIndex = -1, FileName = raw,
                    FileInfo = JsonConvert.SerializeObject(new { width = template.Keys.Length, height = 2, bpp = info.SourceBpp, channels = info.Channels })
                };
                var details = LocalPoiCalculator.CreateDetails(id, points!).ToList();
                foreach (var detail in details) detail.PoiId = null;
                if (db.Insertable(image).ExecuteCommand() != 1 || db.Insertable(details).ExecuteCommand() != template.Keys.Length)
                    throw new InvalidOperationException("KB 结果明细写入不完整。");
                stop.ThrowIfCancellationRequested();
                db.Ado.CommitTran();
                return id;
            }
            catch { db.Ado.RollbackTran(); throw; }
        }
        catch (Exception saveError)
        {
            try
            {
                if (createdPng) File.Delete(png);
                if (writingRaw) File.Delete(raw);
            }
            catch (Exception cleanupError)
            {
                throw new AggregateException("保存 KB 结果和清理文件均失败。", saveError, cleanupError);
            }
            throw;
        }
    }

    public void Dispose()
    {
        image.Dispose();
        output?.Dispose();
    }
}
