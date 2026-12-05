using ColorVision.Algorithms;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.BatchProcessing;
using OpenCvSharp;
using System.Collections;
using System.IO;
using System.Text.Json;

namespace ColorVision.UI.Tests;

public sealed class BatchAlgorithmAnalysisTests
{
    private static readonly AlgorithmId AnalysisId = new("test.batch-analysis");
    private static readonly HashSet<AlgorithmImageFormat> Formats = [AlgorithmImageFormat.Gray8];
    private const AlgorithmHostCapabilities Capabilities = AlgorithmHostCapabilities.Batch
        | AlgorithmHostCapabilities.Headless | AlgorithmHostCapabilities.Local;

    [Theory]
    [InlineData(BatchAnalysisExportFormat.Json)]
    [InlineData(BatchAnalysisExportFormat.CsvBundle)]
    public async Task CancelingWhileWritingTheLastAnalysisPreservesExistingReports(BatchAnalysisExportFormat format)
    {
        using var cancellation = new CancellationTokenSource();
        using var scheduler = new AlgorithmExecutionScheduler(cpuConcurrency: 1);
        var loader = new GrayImageLoader();
        bool releasedBeforeAnalysis = false;
        var processor = CreateProcessor(scheduler, cancellation.Cancel, _ =>
        {
            releasedBeforeAnalysis = loader.LastImage?.IsDisposed == true;
            return "samples";
        }, loader);
        string directory = Directory.CreateTempSubdirectory("ColorVision-BatchAnalysis-").FullName;
        string sourcePath = Path.Combine(directory, "sample.fixture");
        string primary = Path.Combine(directory, format == BatchAnalysisExportFormat.Json ? "sample_analysis.json" : "sample_analysis.csv");
        string companion = Path.Combine(directory, "sample_analysis_samples.csv");
        string[] expected = format == BatchAnalysisExportFormat.Json ? [primary] : [primary, companion];
        try
        {
            foreach (string path in expected) File.WriteAllText(path, $"prior {Path.GetFileName(path)}");
            BatchAlgorithmAnalysisResult result = await processor.ProcessAsync(new BatchAlgorithmAnalysisRequest
            {
                Items = [new BatchImageItem(sourcePath)],
                Invocation = AlgorithmInvocation.Create(AnalysisId, new NoAlgorithmParameters()),
                ExportFormat = format,
                AvoidOverwrite = false,
            }, cancellationToken: cancellation.Token);

            Assert.True(releasedBeforeAnalysis, "The decoded Mat must be released before the provider runs.");
            Assert.True(cancellation.IsCancellationRequested, "The batch must reach table serialization.");
            Assert.Equal(expected.Order(), Directory.GetFiles(directory).Order());
            foreach (string path in expected) Assert.Equal($"prior {Path.GetFileName(path)}", File.ReadAllText(path));
            Assert.True(result.Cancelled);
            BatchAlgorithmAnalysisFileResult canceled = Assert.Single(result.Files);
            Assert.Equal(AlgorithmResultStatus.Cancelled, canceled.Status);
            Assert.Empty(canceled.OutputPaths);
        }
        finally
        {
            foreach (string path in Directory.EnumerateFiles(directory)) File.Delete(path);
            Directory.Delete(directory);
        }
    }

    [Theory]
    [InlineData(BatchAnalysisExportFormat.Json, "sample_analysis.json", "sample_analysis_2.json", "sample_analysis_3.json")]
    [InlineData(BatchAnalysisExportFormat.CsvBundle, "sample_analysis_samples.csv", "sample_analysis_2.csv", "sample_analysis_3.csv")]
    public async Task AvoidOverwriteNumbersReportsAroundExistingFilesAndDirectories(BatchAnalysisExportFormat format,
        string existingFileName, string existingDirectoryName, string expectedReportName)
    {
        using var scheduler = new AlgorithmExecutionScheduler(cpuConcurrency: 1);
        var processor = CreateProcessor(scheduler, static () => { });
        DirectoryInfo folder = Directory.CreateTempSubdirectory("ColorVision-BatchAnalysisExisting-");
        string existingFile = Path.Combine(folder.FullName, existingFileName);
        DirectoryInfo existingDirectory = folder.CreateSubdirectory(existingDirectoryName);
        try
        {
            File.WriteAllText(existingFile, "previous report");
            BatchAlgorithmAnalysisResult result = await processor.ProcessAsync(new BatchAlgorithmAnalysisRequest
            {
                Items = [new BatchImageItem(Path.Combine(folder.FullName, "sample.fixture"))],
                Invocation = AlgorithmInvocation.Create(AnalysisId, new NoAlgorithmParameters()),
                ExportFormat = format,
            });

            BatchAlgorithmAnalysisFileResult report = Assert.Single(result.Files);
            Assert.Equal(AlgorithmResultStatus.Succeeded, report.Status);
            string[] expected = format == BatchAnalysisExportFormat.Json
                ? [expectedReportName] : [expectedReportName, "sample_analysis_3_samples.csv"];
            Assert.Equal(expected, report.OutputPaths.Select(path => Path.GetFileName(path)));
            Assert.Equal(expected.Append(existingFileName).Order(), folder.EnumerateFiles().Select(file => file.Name).Order());
            Assert.Equal("previous report", File.ReadAllText(existingFile));
            Assert.True(Directory.Exists(existingDirectory.FullName));
        }
        finally
        {
            foreach (FileInfo file in folder.EnumerateFiles()) file.Delete();
            existingDirectory.Delete();
            folder.Delete();
        }
    }

    [Theory]
    [InlineData(BatchAnalysisExportFormat.Json, "other/sample.fixture", "sample.json", "sample_2.json", false)]
    [InlineData(BatchAnalysisExportFormat.CsvBundle, "sample_samples.fixture", "sample.csv", "sample_samples_2.csv", false)]
    [InlineData(BatchAnalysisExportFormat.CsvBundle, "sample_samples.csv", "sample_2.csv", "sample_samples_2.csv", false)]
    [InlineData(BatchAnalysisExportFormat.CsvBundle, "sample_samples.csv", "sample_2.csv", "sample_samples_2.csv", true)]
    public async Task BatchKeepsDistinctReportsAndProtectsSelectedSources(BatchAnalysisExportFormat format,
        string secondSourceName, string firstReportName, string secondReportName, bool outputUsesLink)
    {
        using var scheduler = new AlgorithmExecutionScheduler(cpuConcurrency: 1);
        var processor = CreateProcessor(scheduler, static () => { });
        DirectoryInfo root = Directory.CreateTempSubdirectory("ColorVision-BatchAnalysisPaths-");
        string directory = root.CreateSubdirectory("actual").FullName;
        string link = Path.Combine(root.FullName, "alias");
        string firstSource = Path.Combine(directory, "sample.fixture");
        string secondSource = Path.Combine(directory, secondSourceName);
        bool secondSourceIsCsv = Path.GetExtension(secondSource) == ".csv";
        try
        {
            if (outputUsesLink)
            {
                try { Directory.CreateSymbolicLink(link, directory); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
            }
            if (secondSourceIsCsv) File.WriteAllText(secondSource, "selected source contents");
            BatchAlgorithmAnalysisResult result = await processor.ProcessAsync(new BatchAlgorithmAnalysisRequest
            {
                Items = [new BatchImageItem(firstSource), new BatchImageItem(secondSource)],
                Invocation = AlgorithmInvocation.Create(AnalysisId, new NoAlgorithmParameters()),
                OutputDirectory = outputUsesLink ? link : directory,
                PreserveFolderStructure = false,
                Suffix = string.Empty,
                ExportFormat = format,
                AvoidOverwrite = false,
            });

            Assert.Equal(2, result.Succeeded);
            if (secondSourceIsCsv) Assert.Equal("selected source contents", File.ReadAllText(secondSource));
            string[] paths = result.Files.SelectMany(file => file.OutputPaths).ToArray();
            Assert.Equal(paths.Length, paths.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.Equal(firstReportName, Path.GetFileName(result.Files[0].OutputPaths[0]));
            Assert.Equal(secondReportName, Path.GetFileName(result.Files[1].OutputPaths[0]));
            Assert.All(paths, path => Assert.True(File.Exists(path)));
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link);
            foreach (string path in Directory.EnumerateFiles(directory)) File.Delete(path);
            Directory.Delete(directory);
            root.Delete();
        }
    }

    [Fact]
    public async Task AnalysisReportsPreserveDotPrefixedChildDirectoryLikeImageOutput()
    {
        using var scheduler = new AlgorithmExecutionScheduler(cpuConcurrency: 1);
        var processor = CreateProcessor(scheduler, static () => { });
        DirectoryInfo root = Directory.CreateTempSubdirectory("ColorVision-BatchAnalysisLayout-");
        DirectoryInfo input = root.CreateSubdirectory("input");
        DirectoryInfo child = input.CreateSubdirectory("..inspection");
        DirectoryInfo output = root.CreateSubdirectory("output");
        string reportDirectory = Path.Combine(output.FullName, child.Name);
        try
        {
            var item = new BatchImageItem(Path.Combine(child.FullName, "sample.fixture"), input.FullName);
            Assert.Equal(reportDirectory, BatchImageOutput.ResolveOutputDirectory(item, output.FullName, preserveFolderStructure: true));

            var result = await processor.ProcessAsync(new BatchAlgorithmAnalysisRequest
            {
                Items = [item],
                Invocation = AlgorithmInvocation.Create(AnalysisId, new NoAlgorithmParameters()),
                OutputDirectory = output.FullName,
                ExportFormat = BatchAnalysisExportFormat.CsvBundle,
            });

            Assert.Equal(1, result.Succeeded);
            Assert.Equal(new[] { Path.Combine(reportDirectory, "sample_analysis.csv"), Path.Combine(reportDirectory, "sample_analysis_samples.csv") },
                Assert.Single(result.Files).OutputPaths);
        }
        finally
        {
            if (Directory.Exists(reportDirectory)) RemoveReports(reportDirectory);
            RemoveReports(output.FullName);
            child.Delete();
            input.Delete();
            root.Delete();
        }

        static void RemoveReports(string directory)
        {
            foreach (string path in Directory.EnumerateFiles(directory)) File.Delete(path);
            Directory.Delete(directory);
        }
    }

    [Fact]
    public async Task CsvBatchReusesAnEarlierNumberWhenItsCompanionNameChanges()
    {
        using var scheduler = new AlgorithmExecutionScheduler(cpuConcurrency: 1);
        var processor = CreateProcessor(scheduler, static () => { }, source =>
            Path.GetFileName(Path.GetDirectoryName(source)) == "alternate" ? "other" : "samples");
        DirectoryInfo folder = Directory.CreateTempSubdirectory("ColorVision-AnalysisNumberGap-");
        string selectedSource = Path.Combine(folder.FullName, "sample_2_samples.csv");
        try
        {
            File.WriteAllText(selectedSource, "selected source contents");
            BatchImageItem[] items = [new(Path.Combine(folder.FullName, "sample.fixture")),
                new(Path.Combine(folder.FullName, "second", "sample.fixture")),
                new(Path.Combine(folder.FullName, "alternate", "sample.fixture")), new(selectedSource)];
            BatchAlgorithmAnalysisResult result = await processor.ProcessAsync(new BatchAlgorithmAnalysisRequest
            {
                Items = items,
                Invocation = AlgorithmInvocation.Create(AnalysisId, new NoAlgorithmParameters()),
                OutputDirectory = folder.FullName,
                PreserveFolderStructure = false,
                Suffix = string.Empty,
                ExportFormat = BatchAnalysisExportFormat.CsvBundle,
                AvoidOverwrite = false,
            });

            Assert.Equal(items.Length, result.Succeeded);
            Assert.Equal("sample.csv", Path.GetFileName(result.Files[0].OutputPaths[0]));
            Assert.Equal("sample_3.csv", Path.GetFileName(result.Files[1].OutputPaths[0]));
            Assert.Equal("sample_2.csv", Path.GetFileName(result.Files[2].OutputPaths[0]));
            Assert.Equal("selected source contents", File.ReadAllText(selectedSource));
        }
        finally
        {
            foreach (FileInfo file in folder.EnumerateFiles()) file.Delete();
            folder.Delete();
        }
    }

    private static BatchAlgorithmAnalysisProcessor CreateProcessor(AlgorithmExecutionScheduler scheduler, Action onReadRow,
        Func<string?, string>? tableName = null, IBatchImageLoader? loader = null)
    {
        var catalog = new AlgorithmCatalog();
        catalog.Register(new AlgorithmDescriptor(AnalysisId, new AlgorithmVersion(1, 0, 0), "Test", "Test",
            "Produces a table for batch export.", typeof(NoAlgorithmParameters),
            new AlgorithmParameterSchema(1, [], AlgorithmJson.ToElement(new NoAlgorithmParameters())),
            Formats, Capabilities));
        var runtime = new AlgorithmRuntime(catalog, [new TableProvider(onReadRow, tableName)], scheduler);
        return new BatchAlgorithmAnalysisProcessor([loader ?? new GrayImageLoader()], runtime);
    }

    private sealed class GrayImageLoader : IBatchImageLoader
    {
        public IReadOnlyCollection<string> Extensions => [".fixture", ".csv"];
        public Mat? LastImage { get; private set; }
        public Mat Load(string filePath) => LastImage = new(1, 1, MatType.CV_8UC1, Scalar.All(42));
    }

    private sealed class TableProvider(Action onReadRow, Func<string?, string>? tableName) : IImageAlgorithmProvider
    {
        public AlgorithmProviderMetadata Metadata { get; } = new("batch-table", "Batch table", AlgorithmProviderKind.Cpu,
            AlgorithmExecutionPlane.Local, 1, Capabilities, Formats);

        public bool CanExecute(AlgorithmDescriptor descriptor, IReadOnlyList<AlgorithmInput> inputs, out string? reason)
        {
            reason = null;
            return descriptor.Id == AnalysisId;
        }

        public ValueTask<AlgorithmResult> ExecuteAsync(AlgorithmExecutionContext context, CancellationToken cancellationToken)
            => ValueTask.FromResult(new AlgorithmResult
            {
                Status = AlgorithmResultStatus.Succeeded,
                Artifacts = [new AlgorithmTableArtifact(tableName?.Invoke(context.Inputs[0].SourceUri) ?? "samples",
                    [new("Value", "number")], new ObservedRows(onReadRow))],
            });
    }

    private sealed class ObservedRows(Action onRead) : IReadOnlyList<IReadOnlyDictionary<string, JsonElement>>
    {
        public int Count => 1;
        public IReadOnlyDictionary<string, JsonElement> this[int index]
        {
            get
            {
                if (index != 0) throw new ArgumentOutOfRangeException(nameof(index));
                onRead();
                return new Dictionary<string, JsonElement> { ["Value"] = JsonSerializer.SerializeToElement(42) };
            }
        }

        public IEnumerator<IReadOnlyDictionary<string, JsonElement>> GetEnumerator() { yield return this[0]; }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
