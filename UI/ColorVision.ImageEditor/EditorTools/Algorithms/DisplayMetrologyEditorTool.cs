using LocalizedText = global::ColorVision.ImageEditor.DisplayText;
using ColorVision.Algorithms;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.Draw;
using ColorVision.Themes;
using ColorVision.UI;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ColorVision.ImageEditor.EditorTools.Algorithms;

/// <summary>One analysis lifecycle for single images, binocular pairs and an explicitly ordered scan manifest.</summary>
internal sealed class DisplayMetrologyEditorTool(ImageProcessingContext image, DrawEditorContext? draw)
{
    internal sealed class ScanManifest
    {
        public int SchemaVersion { get; set; } = 1;
        public EyeboxScanParameters Parameters { get; set; } = new();
        public string[] Frames { get; set; } = [];
    }

    internal static ScanManifest ReadManifest(string path)
    {
        if (new FileInfo(path).Length > 64 * 1024) throw new InvalidDataException("扫描清单不得超过 64 KiB。");
        var manifest = JsonSerializer.Deserialize<ScanManifest>(File.ReadAllText(path), AlgorithmJson.Options)
            ?? throw new InvalidDataException("扫描清单为空。");
        if (manifest.SchemaVersion != 1 || manifest.Parameters == null || !manifest.Parameters.Validate().IsValid
            || manifest.Frames == null || manifest.Frames.Length != manifest.Parameters.Columns * manifest.Parameters.Rows)
            throw new InvalidDataException("扫描清单须为 schemaVersion=1，并提供与行列数一致的帧列表及有效参数。");
        string directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        manifest.Frames = manifest.Frames.Select(f => string.IsNullOrWhiteSpace(f)
            ? throw new InvalidDataException("扫描清单存在空路径。") : Path.GetFullPath(f, directory)).ToArray();
        if (manifest.Frames.Distinct(StringComparer.OrdinalIgnoreCase).Count() != manifest.Frames.Length)
            throw new InvalidDataException("扫描位置不得重复使用同一文件。");
        return manifest;
    }

    internal static bool SupportsInlineParameters(AlgorithmDescriptor descriptor) =>
        DisplayMetrologyIds.All.Contains(descriptor.Id)
        && descriptor.MinimumInputCount == 1 && descriptor.MaximumInputCount == 1
        && descriptor.Id != DisplayMetrologyIds.RgbCrossRegistration
        && AlgorithmsContextMenu.UsesSpecializedAdapter(descriptor);

    internal static IAlgorithmParameters CreateParameters(AlgorithmDescriptor descriptor) =>
        ReadParameters(descriptor, descriptor.ParameterSchema.Defaults);

    internal static TrailingWidthParameters WithCanvasPois(EditorContext editor, TrailingWidthParameters draft)
    {
        var scope = TransientRoiSelectionSession.CaptureSourceScope(editor.ProcessingContext)
            ?? throw new InvalidOperationException(LocalizedText.Get("请先打开待分析图像。"));
        var selected = editor.DrawEditorContext.SelectionVisual?.SelectVisuals.OfType<IDrawingVisual>().ToHashSet();
        return WithPois(editor.DrawingVisualLists, scope, draft, selected);
    }

    private static TrailingWidthParameters WithPois(IEnumerable<IDrawingVisual> drawings, ImageSelectionScope scope,
        TrailingWidthParameters draft, HashSet<IDrawingVisual>? selected = null)
    {
        // Only editable drawings participate, in canvas order even when selected in a different order.
        var points = new List<TrailingWidthPoi>();
        foreach (var visual in drawings)
        {
            if (selected is { Count: > 0 } && !selected.Contains(visual)) continue;
            var properties = visual.BaseAttribute;
            Point center;
            if (properties is CircleProperties circle) center = circle.Center; // Includes POI point markers.
            else if (properties is RectangleProperties rectangle)
            {
                Rect r = rectangle.Rect;
                center = new(r.Left + r.Width / 2, r.Top + r.Height / 2);
            }
            else continue;
            string? name = properties is ITextProperties text && !string.IsNullOrWhiteSpace(text.Text) ? text.Text : properties.Name;
            points.Add(new(center.X * scope.DpiX / 96, center.Y * scope.DpiY / 96, name));
        }
        if (points.Count == 0 && selected is { Count: > 0 })
            throw new InvalidOperationException(LocalizedText.Get("请选择要测量的点、圆或矩形，或取消选择后测量全部 POI。"));
        if (points.Count == 0)
            throw new InvalidOperationException(LocalizedText.Get("请先加载 POI 模板，或在每个亮方块中心画圆或矩形。"));
        var parameters = AlgorithmJson.Deserialize<TrailingWidthParameters>(AlgorithmJson.ToElement(draft));
        parameters.PoiPoints = points.ToArray();
        return parameters;
    }

    internal IEnumerable<MenuItem> RectangleMenu(object obj, AlgorithmId id, string header)
    {
        if (obj is not IRectangle rectangle || !image.AlgorithmRuntime.Catalog.TryResolve(id, out var descriptor) || descriptor == null) return [];
        MenuItem item = new() { Header = LocalizedText.Get(header) };
        item.Click += async (_, _) =>
        {
            ImageSelectionScope? scope = TransientRoiSelectionSession.CaptureSourceScope(image);
            if (scope != null) await ExecuteAsync(descriptor, rectangleDip: rectangle.Rect, expectedScope: scope);
        };
        if (id != DisplayMetrologyIds.TrailingWidth || obj is not IDrawingVisual { BaseAttribute: RectangleProperties } visual)
            return [item];
        var single = new MenuItem { Header = LocalizedText.Get("方块拖尾宽度（仅此 POI）") };
        single.Click += async (_, _) =>
        {
            var scope = TransientRoiSelectionSession.CaptureSourceScope(image);
            if (scope == null) return;
            var parameters = WithPois([visual], scope, LocalAlgorithmPreferences.Current.Create<TrailingWidthParameters>());
            await ExecuteAsync(descriptor, expectedScope: scope, inlineParameters: parameters);
        };
        return [single, item];
    }

    private static IAlgorithmParameters ReadParameters(AlgorithmDescriptor descriptor, JsonElement values) =>
        values.Deserialize(descriptor.ParameterType, AlgorithmJson.Options) as IAlgorithmParameters
        ?? throw new InvalidOperationException("参数无法创建。");

    public async Task ExecuteAsync(AlgorithmDescriptor descriptor,
        Rect? rectangleDip = null, ImageSelectionScope? expectedScope = null, IAlgorithmParameters? inlineParameters = null,
        Action<AlgorithmResult, Func<AlgorithmResult, Window>>? workbench = null)
    {
        var owner = AlgorithmAnalysisWindowOwner.Capture();
        var inputs = new List<AlgorithmInput>();
        AlgorithmInvocation? invocation = null;
        CancellationTokenSource? cancellation = null;
        ImageAlgorithmProgressWindow? progress = null;
        bool presented = false;
        try
        {
            if (inlineParameters != null && (!SupportsInlineParameters(descriptor) || inlineParameters.GetType() != descriptor.ParameterType))
                throw new InvalidDataException("当前算法不支持这组分析台参数。");
            IAlgorithmParameters parameters = inlineParameters ?? CreateParameters(descriptor);
            if (inlineParameters == null && SupportsInlineParameters(descriptor))
                parameters = (IAlgorithmParameters)LocalAlgorithmPreferences.Restore(parameters, LocalAlgorithmPreferences.Current.Saved(parameters.GetType()));
            string[] paths = [];
            if (descriptor.Id == DisplayMetrologyIds.Eyebox)
            {
                var dialog = new OpenFileDialog { Title = LocalizedText.Get("选择 Eyebox 扫描清单（行优先排列）"), Filter = "扫描清单|*.json", CheckFileExists = true };
                if (dialog.ShowDialog(owner.Current) != true) return;
                ScanManifest manifest = ReadManifest(dialog.FileName);
                parameters = manifest.Parameters; paths = manifest.Frames;
            }
            if (parameters is RgbCrossRegistrationParameters rgbCross)
            {
                var editor = new RgbCrossConfigurationWindow(RgbCrossConfigurationDraft.SerializeParameters(rgbCross, includeJudgment: true), includeJudgment: true)
                    { Owner = owner.Current, WindowStartupLocation = WindowStartupLocation.CenterOwner };
                if (editor.ShowDialog() != true) return;
                parameters = editor.ResultParameters!;
            }
            else if (inlineParameters == null)
            {
                bool submitted = false;
                var editor = new PropertyEditorWindow(parameters, PropertyEditorEditMode.Transactional) { Title = descriptor.Name, Owner = owner.Current };
                editor.Submitted += (_, _) => submitted = true;
                editor.ShowDialog();
                if (!submitted) return;
            }
            var validation = parameters.Validate();
            if (!validation.IsValid) throw new InvalidDataException(string.Join("; ", validation.Issues.Select(i => i.Message)));
            // The non-modal editor can change while a calibrated luminance frame is being acquired.
            if (inlineParameters != null) parameters = ReadParameters(descriptor, AlgorithmJson.ToElement(parameters));
            if (descriptor.Id == DisplayMetrologyIds.Binocular)
            {
                var dialog = new OpenFileDialog { Title = LocalizedText.Get("当前图像为左眼：选择右眼图像"), Filter = "图像|*.png;*.tif;*.tiff;*.bmp", CheckFileExists = true };
                if (dialog.ShowDialog(owner.Current) != true) return;
                paths = [dialog.FileName];
            }
            if (parameters is EyeboxScanParameters scan && paths.Length != scan.Columns * scan.Rows)
                throw new InvalidDataException("编辑后的扫描行列数与清单文件数不一致。");
            Guid document = image.DocumentInstanceId;
            var luminanceSource = image.LuminanceSource;
            var source = parameters switch
            {
                RingGhostMeasurementParameters => await ImageAlgorithmInputFactory.AcquireForRingGhostAsync(image, expectedScope, CancellationToken.None),
                LineGhostParameters or TrailingWidthParameters or FieldSfrParameters => await ImageAlgorithmInputFactory.TryAcquireLuminanceAsync(image, expectedScope, CancellationToken.None)
                    ?? ImageAlgorithmInputFactory.Acquire(image, expectedScope),
                _ => ImageAlgorithmInputFactory.Acquire(image, expectedScope, descriptor.Id == DisplayMetrologyIds.Binocular ? "left" : "source")
            };
            inputs.Add(source);
            if (!long.TryParse(source.SourceRevision, NumberStyles.Integer, CultureInfo.InvariantCulture, out long revision))
                throw new InvalidDataException("无法取得当前图像版本。");
            if (descriptor.Id == DisplayMetrologyIds.Eyebox) { source.Image.Dispose(); inputs.Clear(); }
            RectangleAlgorithmRoi? roi = rectangleDip is Rect selected
                ? new(selected.X * source.Image.DpiX / 96, selected.Y * source.Image.DpiY / 96, selected.Width * source.Image.DpiX / 96, selected.Height * source.Image.DpiY / 96) : null;
            var review = parameters is TrailingWidthParameters or LineGhostParameters
                ? new PointProfileReview(new(image, new(document, revision, source.Image.Width, source.Image.Height, source.Image.DpiX, source.Image.DpiY)),
                    roi == null ? null : AlgorithmPixelRoi.Create(roi, source.Image), source.Image.Format, source.ColorSpace == AlgorithmInput.CieLuminance)
                : null;
            var curves = parameters is FieldSfrParameters or WhiteFrameChromaticAberrationParameters or RgbCrossRegistrationParameters
                ? new DisplayCurveReview(new(image, new(document, revision, source.Image.Width, source.Image.Height, source.Image.DpiX, source.Image.DpiY)),
                    parameters, source.Image.Format, source.ColorSpace == AlgorithmInput.CieLuminance)
                : null;
            invocation = AlgorithmInvocation.Create(descriptor.Id, parameters, roi);
            if (SupportsInlineParameters(descriptor)) LocalAlgorithmPreferences.Current.Commit(parameters);
            cancellation = ImageAlgorithmAnalysisSession.Begin(image, document, revision, Guid.NewGuid(), invocation.InvocationId);
            progress = new ImageAlgorithmProgressWindow(descriptor.Name, cancellation);
            if (!owner.TryAssign(progress)) return;
            progress.Show();
            for (int i = 0; i < paths.Length; i++)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                AlgorithmImageBuffer buffer = await Task.Run(() => LoadFrame(paths[i]), cancellation.Token);
                inputs.Add(new AlgorithmInput { Name = descriptor.Id == DisplayMetrologyIds.Binocular ? "right" : $"sample-{i}", Image = buffer,
                    Ownership = AlgorithmInputOwnership.Transferred, SourceUri = paths[i], ColorSpace = "encoded-device-values" });
            }
            if (!ImageAlgorithmAnalysisSession.IsCurrent(image, document, revision, invocation.InvocationId)) return;
            var result = await image.AlgorithmRuntime.Runner.RunAsync(new AlgorithmRunRequest
            {
                Invocation = invocation, Inputs = inputs,
                RequiredCapabilities = AlgorithmHostCapabilities.Interactive | AlgorithmHostCapabilities.Local
                    | (inputs.Count > 1 ? AlgorithmHostCapabilities.MultiInput : 0) | (roi != null ? AlgorithmHostCapabilities.Roi : 0),
                Progress = new Progress<AlgorithmProgress>(value => progress.Report(value)),
            }, cancellation.Token);
            if (descriptor.Id == DisplayMetrologyIds.RingGhost && source.ColorSpace == AlgorithmInput.CieLuminance
                && result.Status == AlgorithmResultStatus.Succeeded && luminanceSource != null
                && ReferenceEquals(luminanceSource, image.LuminanceSource)
                && ImageAlgorithmAnalysisSession.IsCurrent(image, document, revision, invocation.InvocationId))
            {
                try { result = await luminanceSource.CheckRingGhostSaturationAsync(result, cancellation.Token); }
                catch { result.Dispose(); throw; }
            }
            progress.Complete();
            ImageAlgorithmAnalysisSession.CompleteRun(image, invocation.InvocationId, cancellation);
            if (result.Status == AlgorithmResultStatus.Cancelled || cancellation.IsCancellationRequested
                || !ImageAlgorithmAnalysisSession.CanPresent(image, document, revision, invocation.InvocationId, out var previous))
            { result.Dispose(); return; }
            if (result.Status != AlgorithmResultStatus.Succeeded)
            {
                string message = string.Join(Environment.NewLine, result.Failures.Select(f => descriptor.Id == DisplayMetrologyIds.RingGhost
                    ? LocalizedText.Get(f.Message) : $"[{f.Code}] {f.Message}"));
                result.Dispose(); throw new InvalidDataException(message);
            }
            if (workbench != null)
            {
                workbench(result, value => new DisplayMetrologyResultWindow(value, descriptor.Name, image, null, review, curves));
                return;
            }
            presented = AlgorithmAnalysisResultWindowTransaction.TryShow(result, owner,
                value => new DisplayMetrologyResultWindow(value, descriptor.Name, image, descriptor.Id == DisplayMetrologyIds.Eyebox ? null : draw, review, curves),
                window => ImageAlgorithmAnalysisSession.Present(image, invocation.InvocationId, window),
                () => ImageAlgorithmAnalysisSession.Release(image, invocation.InvocationId), previous, out var failure);
            if (failure != null) throw failure;
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (owner.IsAvailable && cancellation?.IsCancellationRequested != true)
                AlgorithmAnalysisMessageBox.Show(owner, error.Message, descriptor.Name, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            foreach (var input in inputs) input.Image.Dispose();
            progress?.Complete();
            if (invocation != null)
            {
                if (cancellation != null) ImageAlgorithmAnalysisSession.CompleteRun(image, invocation.InvocationId, cancellation);
                if (!presented) ImageAlgorithmAnalysisSession.Release(image, invocation.InvocationId);
            }
            cancellation?.Dispose();
        }
    }

    internal static AlgorithmImageBuffer LoadFrame(string path)
    {
        using var stream = File.OpenRead(path);
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.None);
        if (decoder.Frames.Count != 1) throw new InvalidDataException("每个扫描文件必须只有一帧。");
        return ImageAlgorithmInputFactory.Copy(decoder.Frames[0]);
    }
}

internal sealed record TrailingWidthSummary(TrailingWidthMeasurement Measurement, string? Maximum)
{
    public static string PointName(TrailingWidthBlock block)
    {
        string id = $"P{block.Point}";
        string? name = block.PoiName?.ReplaceLineEndings(" ").Trim();
        return string.IsNullOrEmpty(name) || name == id ? id : $"{id} ({name})";
    }

    public static TrailingWidthSummary? From(AlgorithmResult result)
    {
        if (result.AlgorithmId != DisplayMetrologyIds.TrailingWidth ||
            result.GetArtifact<AlgorithmStructuredDataArtifact>("trailing-measurement") is not { } grid)
            return null;

        var maximum = result.Artifacts.OfType<AlgorithmMeasurementArtifact>().SelectMany(a => a.Measurements)
            .FirstOrDefault(m => m.Name == "maximum_trailing_width");
        return new(AlgorithmJson.Deserialize<TrailingWidthMeasurement>(grid.Data), maximum?.Value.ToString("G8", CultureInfo.InvariantCulture));
    }
}

internal sealed class DisplayMetrologyResultWindow : Window, IDisposable
{
    private readonly AlgorithmResult _result;
    private AlgorithmAnalysisResultPresentation? _presentation;
    private IDisposable? _overlay;
    private bool _disposed;

    public DisplayMetrologyResultWindow(AlgorithmResult result, string title, ImageProcessingContext image, DrawEditorContext? draw,
        PointProfileReview? review = null, DisplayCurveReview? curves = null)
    {
        _result = result;
        try
        {
            Title = title; Width = 1050; Height = 720; MinWidth = 650; MinHeight = 400;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            this.ApplyCaption();
            _presentation = DefaultAlgorithmAnalysisResultPresenter.CreatePresentation(result, title);
            if (result.AlgorithmId == DisplayMetrologyIds.RingGhost)
            {
                SetResourceReference(BackgroundProperty, "GlobalBackground");
                SetResourceReference(ForegroundProperty, "GlobalTextBrush");
                Content = DefaultAlgorithmAnalysisResultPresenter.CreateContent(_presentation, RingGhostResultView.Create(result));
            }
            else Content = CreateMeasurementTables(_presentation, review, curves);
            if (draw != null) _overlay = AlgorithmOverlayRenderer.Apply(image, draw, result);
            Closed += (_, _) => Dispose();
        }
        catch { Dispose(); throw; }
    }

    private DockPanel CreateMeasurementTables(AlgorithmAnalysisResultPresentation presentation, PointProfileReview? review, DisplayCurveReview? curves)
    {
        var result = presentation.Result;
        var content = (DockPanel)DefaultAlgorithmAnalysisResultPresenter.CreateContent(presentation);
        content.Background = SystemColors.WindowBrush;
        if (result.AlgorithmId == DisplayMetrologyIds.RgbCrossRegistration)
        {
            var export = new Button { Content = LocalizedText.Get("导出十字 JSON"), Margin = new Thickness(8), HorizontalAlignment = HorizontalAlignment.Left };
            export.Click += (_, _) =>
            {
                var dialog = new Microsoft.Win32.SaveFileDialog { Filter = "JSON|*.json", FileName = $"RgbCross_{result.InvocationId:N}.json", OverwritePrompt = false };
                if (dialog.ShowDialog(this) != true) return;
                try { RgbCrossMeasurementExporter.Export(result, dialog.FileName); }
                catch (Exception ex) { MessageBox.Show(this, ex.Message, LocalizedText.Get("导出十字 JSON")); }
            };
            DockPanel.SetDock(export, Dock.Top); content.Children.Insert(0, export);
        }

        var tabs = content.Children.OfType<TabControl>().Single();
        var summary = new DataTable();
        summary.Columns.Add("指标"); summary.Columns.Add("数值"); summary.Columns.Add("单位");
        var widths = TrailingWidthSummary.From(result);
        var lines = review != null && result.AlgorithmId == DisplayMetrologyIds.LineGhost
            && result.GetArtifact<AlgorithmStructuredDataArtifact>("line-ghost-measurement") is { } data
            ? AlgorithmJson.Deserialize<LineGhostMeasurement>(data.Data) : null;
        if (review != null && (widths != null || lines != null))
        {
            var hint = new TextBlock { Text = review.Hint(lines != null), Margin = new Thickness(10, 4, 10, 6), TextWrapping = TextWrapping.Wrap };
            DockPanel.SetDock(hint, Dock.Bottom);
            content.Children.Insert(content.Children.IndexOf(tabs), hint);
        }
        if (widths != null)
        {
            foreach (string direction in new[] { "上", "下", "左", "右" })
                summary.Columns.Add($"{LocalizedText.Get(direction)} (px)");
            summary.Rows.Add(Label("maximum_trailing_width"), widths.Maximum ?? "—", "px");
            foreach (var b in widths.Measurement.Blocks)
                summary.Rows.Add(TrailingWidthSummary.PointName(b), b.MaxPx?.ToString() ?? "N/A", "px",
                    b.TopPx, b.BottomPx, b.LeftPx, b.RightPx);
            foreach (var metric in result.Artifacts.OfType<AlgorithmMeasurementArtifact>().SelectMany(a => a.Measurements)
                .Where(m => m.Name is "maximum_left_width" or "maximum_right_width" or "maximum_top_width" or "maximum_bottom_width"))
                summary.Rows.Add(Label(metric.Name), metric.Value.ToString("G8", CultureInfo.InvariantCulture), metric.Unit);
        }
        else
        {
            foreach (var metric in result.Artifacts.OfType<AlgorithmMeasurementArtifact>().SelectMany(a => a.Measurements))
                summary.Rows.Add(Label(metric.Name), metric.Value.ToString("G8", CultureInfo.InvariantCulture), metric.Unit);
        }
        var summaryGrid = CreateTable(summary);
        if (curves != null)
        {
            curves.AttachSummary(this, result, summary, summaryGrid);
            var hint = new TextBlock { Text = curves.Hint, Margin = new Thickness(10, 4, 10, 6), TextWrapping = TextWrapping.Wrap };
            DockPanel.SetDock(hint, Dock.Bottom);
            content.Children.Insert(content.Children.IndexOf(tabs), hint);
        }
        if (widths != null && review != null)
            review.Attach(this, summaryGrid, summary, widths.Measurement, firstPointRow: 1);
        if (lines != null) review!.Attach(this, summaryGrid, summary, lines);
        tabs.Items.Insert(0, new TabItem { Header = LocalizedText.Get("测量汇总"), Content = summaryGrid });
        int position = 1;
        foreach (var artifact in result.Artifacts.OfType<AlgorithmTableArtifact>())
        {
            var table = new DataTable();
            foreach (var column in artifact.Columns) table.Columns.Add(column.Name);
            foreach (var row in artifact.Rows)
                table.Rows.Add(artifact.Columns.Select(column => row.TryGetValue(column.Name, out var value) && value.ValueKind != JsonValueKind.Null
                    ? value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) ? number.ToString("G8", CultureInfo.InvariantCulture) : value.ToString() : "—").ToArray());
            var grid = CreateTable(table);
            curves?.AttachTable(this, result, artifact, table, grid);
            if (widths != null && review != null && artifact.Name == "trailing-width")
                review.Attach(this, grid, table, widths.Measurement, firstPointRow: 0);
            if (lines != null && artifact.Name == "line-ghost")
                review!.Attach(this, grid, table, lines);
            tabs.Items.Insert(position++, new TabItem { Header = Label(artifact.Name), Content = grid });
        }
        tabs.SelectedIndex = 0;
        RenderOptions.SetBitmapScalingMode(content, BitmapScalingMode.NearestNeighbor);
        return content;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _overlay?.Dispose(); _presentation?.Dispose(); _result.Dispose();
        if (IsVisible) Close();
    }

    private static DataGrid CreateTable(DataTable table) => new()
    {
        ItemsSource = table.DefaultView, IsReadOnly = true, AutoGenerateColumns = true,
        CanUserAddRows = false, CanUserDeleteRows = false, EnableRowVirtualization = true,
        EnableColumnVirtualization = true, GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
        HeadersVisibility = DataGridHeadersVisibility.Column, Margin = new Thickness(8), FontSize = 13, MinRowHeight = 26,
    };

    private string Label(string name) => Label(name, _result.AlgorithmId);

    internal static string Label(string name, AlgorithmId algorithmId) => name switch
    {
        "line-ghost" => LocalizedText.Get("五点重影明细"),
        "RGB-cross-profile-quality" => LocalizedText.Get("十字采样线明细"),
        _ when algorithmId == DisplayMetrologyIds.LineGhost && name.StartsWith("X_", StringComparison.Ordinal) => $"竖线 X  {name[2..]}",
        _ when algorithmId == DisplayMetrologyIds.LineGhost && name.StartsWith("Y_", StringComparison.Ordinal) => $"横线 Y  {name[2..]}",
        "bright_point_candidates" => LocalizedText.Get("亮点候选数"), "dark_point_candidates" => LocalizedText.Get("暗点候选数"),
        "line_candidates" => LocalizedText.Get("线缺陷候选数"), "mura_candidates" => LocalizedText.Get("Mura 候选数"),
        "excluded_border" => LocalizedText.Get("排除边界宽度"), "analyzed_pixels" => LocalizedText.Get("有效分析像素数"),
        "valid_pairs" => LocalizedText.Get("有效通道对应点"), "invalid_pairs" => LocalizedText.Get("无效通道对应点"),
        "maximum_color_displacement" => LocalizedText.Get("最大套色偏移"), "rms_color_displacement" => LocalizedText.Get("套色偏移均方根"),
        "valid_crosses" => LocalizedText.Get("RGB 测量完整点数"), "invalid_crosses" => LocalizedText.Get("RGB 测量不完整点数"),
        "passed_crosses" => LocalizedText.Get("OK 十字数"), "failed_crosses" => LocalizedText.Get("NG 十字数"),
        "maximum_r_to_g_edge_offset" => LocalizedText.Get("R-G 最大边缘分离"), "maximum_b_to_g_edge_offset" => LocalizedText.Get("B-G 最大边缘分离"),
        "maximum_cross_axis_separation" => LocalizedText.Get("十字轴线最大 RGB 分离"), "maximum_cross_edge_separation" => LocalizedText.Get("十字边缘最大 RGB 分离"),
        "rms_cross_edge_separation" => LocalizedText.Get("十字边缘分离均方根"), "configured_edge_separation_limit" => LocalizedText.Get("配置的边缘分离上限"),
        "overall_threshold_result" => LocalizedText.Get("十字总体判定（1=OK，0=NG）"),
        "valid_alignment_cells" => LocalizedText.Get("有效对准分区"), "invalid_alignment_cells" => LocalizedText.Get("无效对准分区"),
        "mean_horizontal_disparity" => LocalizedText.Get("平均水平视差"), "mean_vertical_disparity" => LocalizedText.Get("平均垂直视差"),
        "right_over_left_scale" => LocalizedText.Get("右眼 / 左眼倍率"), "right_rotation_clockwise" => LocalizedText.Get("右眼相对旋转（顺时针）"),
        "similarity_residual_rms" => LocalizedText.Get("相似变换残差均方根"), "mean_right_over_left_signal" => LocalizedText.Get("平均右眼 / 左眼信号比"),
        "valid_signal_cells" => LocalizedText.Get("有效信号分区"), "candidate_count" => algorithmId == DisplayMetrologyIds.RgbCrossRegistration ? LocalizedText.Get("十字候选数") : LocalizedText.Get("杂散光候选数"),
        "primary_peak_above_background" => LocalizedText.Get("扣背景后主像峰值"), "outside_integral_over_primary_region" => LocalizedText.Get("外部积分 / 主像积分"),
        "outside_mean_over_primary_peak" => LocalizedText.Get("外部平均值 / 主像峰值"), "accepted_sample_count" => LocalizedText.Get("满足阈值的采样点"),
        "reference_valid_pixels" => LocalizedText.Get("参考帧有效像素"), "four_corner_accepted_mesh_area" => LocalizedText.Get("四角满足阈值的网格面积"),
        "sampled_span_x" => LocalizedText.Get("X 扫描跨度"), "sampled_span_y" => LocalizedText.Get("Y 扫描跨度"),
        "valid_edge_cells" => LocalizedText.Get("有效斜边分区"), "invalid_edge_cells" => LocalizedText.Get("无效斜边分区"),
        "valid_blocks" => LocalizedText.Get("有效方块数"), "invalid_blocks" => LocalizedText.Get("无效方块数"),
        "maximum_left_width" => LocalizedText.Get("有效方块左侧最大拖尾宽度"), "maximum_right_width" => LocalizedText.Get("有效方块右侧最大拖尾宽度"),
        "maximum_top_width" => LocalizedText.Get("有效方块上侧最大拖尾宽度"), "maximum_bottom_width" => LocalizedText.Get("有效方块下侧最大拖尾宽度"),
        "maximum_trailing_width" => LocalizedText.Get("最大拖尾宽度"), "trailing-width" => LocalizedText.Get("方块拖尾明细"),
        "mtf50_crossing_cells" => LocalizedText.Get("测得 MTF50 的分区"), "minimum_field_mtf50" => LocalizedText.Get("视场最小 MTF50"),
        "maximum_field_mtf50" => LocalizedText.Get("视场最大 MTF50"), "RGB-displacement" => LocalizedText.Get("RGB 位移明细"), "RGB-cross-separation" => LocalizedText.Get("十字 RGB 分离明细"),
        "binocular-field" => LocalizedText.Get("左右眼分区明细"), "binocular-channel-consistency" => LocalizedText.Get("左右眼颜色通道"),
        "defect-candidates" => LocalizedText.Get("缺陷候选明细"), "stray-light-candidates" => LocalizedText.Get("杂散光候选明细"),
        "eyebox-scan" => LocalizedText.Get("Eyebox 采样点"), "field-sfr" => LocalizedText.Get("视场清晰度"), "sfr-curves" => LocalizedText.Get("SFR 曲线数据"),
        _ => name,
    };
}

/// <summary>Run directly inside a drawn rectangle without changing or cropping the source document.</summary>
public sealed class RgbCrossRectangleContextMenu(ImageProcessingContext image, DrawEditorContext draw) : IDVContextMenu, IAlgorithmCatalogBoundMenu
{
    public AlgorithmInteractiveGroupPresentation AnalysisGroup => AlgorithmMenuGroups.ColorRegistration;

    public AlgorithmId AlgorithmId => DisplayMetrologyIds.RgbCrossRegistration;
    public bool RequiresRoi => true;
    public Type ContextType => typeof(IRectangle);

    public IEnumerable<MenuItem> GetContextMenuItems(object obj) =>
        new DisplayMetrologyEditorTool(image, draw).RectangleMenu(obj, AlgorithmId, "十字 RGB 分离...");
}

public sealed class LineGhostRectangleContextMenu(ImageProcessingContext image, DrawEditorContext draw) : IDVContextMenu, IAlgorithmCatalogBoundMenu
{
    public AlgorithmInteractiveGroupPresentation AnalysisGroup => AlgorithmMenuGroups.Defects;
    public AlgorithmId AlgorithmId => DisplayMetrologyIds.LineGhost;
    public bool RequiresRoi => true;
    public Type ContextType => typeof(IRectangle);

    public IEnumerable<MenuItem> GetContextMenuItems(object obj) =>
        new DisplayMetrologyEditorTool(image, draw).RectangleMenu(obj, AlgorithmId, "Algorithm_LineGhost");
}

public sealed class TrailingWidthRectangleContextMenu(ImageProcessingContext image, DrawEditorContext draw) : IDVContextMenu, IAlgorithmCatalogBoundMenu
{
    public AlgorithmInteractiveGroupPresentation AnalysisGroup => AlgorithmMenuGroups.Defects;
    public AlgorithmId AlgorithmId => DisplayMetrologyIds.TrailingWidth;
    public bool RequiresRoi => true;
    public Type ContextType => typeof(IRectangle);

    public IEnumerable<MenuItem> GetContextMenuItems(object obj) =>
        new DisplayMetrologyEditorTool(image, draw).RectangleMenu(obj, AlgorithmId, "Algorithm_TrailingWidth");
}
