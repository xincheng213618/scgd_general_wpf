using ColorVision.Algorithms;
using ColorVision.Core;
using ColorVision.FileIO;
using FlowEngineLib;
using ColorVision.ImageEditor.Algorithms.Evidence;
using ProjectARVRPro.AlgorithmEvidence;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ProjectARVRPro.Tests;

[Collection(nameof(FlowExecutionStatusTestGroup))]
public sealed class AlgorithmEvidenceTests
{
    [Fact]
    public void InitialPatternRecordSelectsItsEvidenceCategoryAndKeepsSourceFiltering()
    {
        Assert.True(ArvrEvidenceImages.Matches(new() { Model = "OpticCenter_Fast_JX2.0" }, EvidenceCategory.RgbCross));
        Assert.True(ArvrEvidenceImages.Matches(new() { Model = "Distortion_Test_JX2.0" }, EvidenceCategory.Distortion));
        Assert.False(ArvrEvidenceImages.Matches(new() { Model = "NotDistortion" }, EvidenceCategory.Distortion));
        Assert.True(ArvrEvidenceImages.Matches(new() { Model = "发光区_左眼" }, EvidenceCategory.LuminousArea));
        Assert.True(ArvrEvidenceImages.Matches(new() { Model = "光学中心_右眼" }, EvidenceCategory.RgbCross));
        Assert.True(ArvrEvidenceImages.Matches(new() { Model = "點陣畸變" }, EvidenceCategory.Distortion));
        ProjectARVRReuslt cross = new() { Model = "White51_Test", ProcessTypeFullName = typeof(ProjectARVRPro.Process.OpticCenter.RgbCrossProcess).FullName };
        Assert.True(ArvrEvidenceImages.Matches(cross, EvidenceCategory.RgbCross));
        Assert.False(ArvrEvidenceImages.Matches(cross, EvidenceCategory.LuminousArea));
    }

    [Fact]
    public void SourcesIncludeUnmarkedFallbackAndNeverUseAnnotatedResult()
    {
        ProjectARVRReuslt record = new() { FileName = "removed.cvraw", SavedSourceImageFileName = "source.tiff", SavedResultImageFileName = "marked.png" };
        Assert.Equal("source.tiff", Assert.Single(ArvrEvidenceImages.GetSources(record, path => path != "removed.cvraw")).FilePath);
        Assert.Empty(ArvrEvidenceImages.GetSources(new() { SavedResultImageFileName = "marked.png" }, _ => true));
        Assert.True(ArvrEvidenceImages.Matches(new() { Model = "White51_Test_JX2.0" }, EvidenceCategory.LuminousArea));
        Assert.True(ArvrEvidenceImages.Matches(new() { Model = "Test-W51" }, EvidenceCategory.LuminousArea));
        Assert.False(ArvrEvidenceImages.Matches(new() { Model = "White510" }, EvidenceCategory.LuminousArea));
    }

    [Theory]
    [InlineData("error")]
    [InlineData("adapter-canceled")]
    [InlineData("adapter-task-canceled")]
    public void ComparisonUsesSameInputAndOneAlgorithmFailureDoesNotStopOthers(string failureKind)
    {
        using CancellationTokenSource adapterCancellation = new();
        adapterCancellation.Cancel();
        Exception failure = failureKind switch
        {
            "adapter-canceled" => new OperationCanceledException("adapter canceled", adapterCancellation.Token),
            "adapter-task-canceled" => new TaskCanceledException("adapter task canceled", null, adapterCancellation.Token),
            _ => new InvalidOperationException("failure")
        };
        IntPtr pixels = Marshal.AllocHGlobal(1);
        try
        {
            Marshal.WriteByte(pixels, 123);
            HImage image = new() { rows = 1, cols = 1, channels = 1, depth = 8, stride = 1, pData = pixels, isDispose = true };
            List<string> calls = [];
            IReadOnlyList<ImageEvidenceObservation> results = ImageEvidenceRunner.Run(image,
            [
                new("test.broken", "旧算法", input => { calls.Add("old"); Assert.Equal(pixels, input.pData); throw failure; }),
                new("test.working", "新算法", input => { calls.Add("new"); Assert.Equal(123, Marshal.ReadByte(input.pData)); return Success("test.working"); })
            ]);
            Assert.Equal(["old", "new"], calls);
            Assert.Equal(AlgorithmResultStatus.Failed, results[0].Result.Status);
            Assert.Equal("ExecutionError", Assert.Single(results[0].Result.Failures).Code);
            Assert.Equal(AlgorithmResultStatus.Succeeded, results[1].Result.Status);
            Assert.Equal(123, Marshal.ReadByte(pixels));
            foreach (ImageEvidenceObservation result in results) result.Result.Dispose();
        }
        finally { Marshal.FreeHGlobal(pixels); }
    }

    [Fact]
    public void CancellationDisposesCompletedArtifactsAndDoesNotStartNextAlgorithm()
    {
        using CancellationTokenSource cancellation = new();
        AlgorithmResult first = Success("test.first");
        Assert.Throws<OperationCanceledException>(() => ImageEvidenceRunner.Run(new HImage(),
        [
            new("test.first", "first", _ => { cancellation.Cancel(); return first; }),
            new("test.second", "second", _ => throw new Xunit.Sdk.XunitException("Unexpected second call"))
        ], cancellation.Token));
        Assert.True(first.IsDisposed);
    }

    [Fact]
    public void CallerCancellationThrownByAlgorithmDisposesEarlierArtifactsAndStopsComparison()
    {
        using CancellationTokenSource cancellation = new();
        AlgorithmResult first = Success("test.first");
        Assert.Throws<OperationCanceledException>(() => ImageEvidenceRunner.Run(new HImage(),
        [
            new("test.first", "first", _ => first),
            new("test.canceling", "canceling", _ =>
            {
                cancellation.Cancel();
                throw new OperationCanceledException(cancellation.Token);
            }),
            new("test.third", "third", _ => throw new Xunit.Sdk.XunitException("Unexpected third call"))
        ], cancellation.Token));
        Assert.True(first.IsDisposed);
    }

    [Fact]
    public void NextImageSkipsRemovedFilesAndReplacesPreviousObservations()
    {
        string directory = Path.Combine(Path.GetTempPath(), "ColorVision-Evidence-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            RunOnSimplifiedChineseStaThread(() =>
            {
                string source = Path.Combine(directory, "source.png");
                PngBitmapEncoder encoder = new();
                encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(2, 2, 96, 96, PixelFormats.Rgb48, null,
                    new ushort[] { 1000, 2000, 3000, 1000, 2000, 3000, 1000, 2000, 3000, 1000, 2000, 3000 }, 12)));
                using (FileStream stream = File.Create(source)) encoder.Save(stream);
                int calls = 0;
                AlgorithmEvidenceWindow window = new(
                [
                    new() { Id = 1, Model = "W51", FileName = Path.Combine(directory, "missing.png") },
                    new() { Id = 2, Model = "W51", FileName = source },
                    new() { Id = 3, Model = "W51", FileName = Path.Combine(directory, "also-missing.png") },
                    new() { Id = 4, Model = "W51", FileName = source }
                ], algorithms: [new("test.validation", "Test", image =>
                {
                    Assert.Equal(16, image.depth);
                    Assert.Equal(3, image.channels);
                    Assert.Equal(3000, Marshal.ReadInt16(image.pData));
                    Assert.Equal(1000, Marshal.ReadInt16(image.pData, 4));
                    Interlocked.Increment(ref calls);
                    return Success("test.validation");
                })]);
                try
                {
                    Complete(window.ResetAsync());
                    Assert.Equal(0, calls);
                    Complete(window.RunCurrentAsync());
                    Assert.Equal(1, calls);
                    Complete(window.NavigateAsync(1));
                    Assert.Equal(1, calls);
                    Complete(window.RunCurrentAsync());
                    Assert.Equal(2, calls);
                }
                finally { window.Close(); }
            });
        }
        finally
        {
            foreach (string file in Directory.EnumerateFiles(directory)) File.Delete(file);
            Directory.Delete(directory);
        }
    }

    private static AlgorithmResult Success(string id) => new() { AlgorithmId = new AlgorithmId(id), Status = AlgorithmResultStatus.Succeeded };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HistoryShareUsesTheRightClickedRowEvenWhenSelectionChangesAndIgnoresAnnotatedImages(bool details)
    {
        WithSource(path =>
        {
            ProjectARVRReuslt row = new() { FileName = path + ".missing", SavedSourceImageFileName = path };
            ProjectARVRReuslt other = new() { SavedResultImageFileName = path };
            System.Windows.Controls.Primitives.Selector list = details ? new DataGrid { IsReadOnly = true } : new ListView();
            list.ItemsSource = new[] { row, other };
            list.SelectedItem = other;
            var share = ResultImageUploadMenu.Create(list);
            list.ContextMenu = new ContextMenu { Items = { share } };
            var window = new System.Windows.Window
            {
                Content = list, Width = 500, Height = 300, ShowActivated = false, ShowInTaskbar = false, Opacity = 0
            };

            void OpenRow(int index)
            {
                var container = Assert.IsAssignableFrom<Control>(list.ItemContainerGenerator.ContainerFromIndex(index));
                var opening = (ContextMenuEventArgs)RuntimeHelpers.GetUninitializedObject(typeof(ContextMenuEventArgs));
                opening.RoutedEvent = ContextMenuService.ContextMenuOpeningEvent;
                container.RaiseEvent(opening);
            }

            try
            {
                window.Show();
                window.UpdateLayout();
                var enabled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                share.IsEnabledChanged += (_, _) => { if (share.IsEnabled) enabled.TrySetResult(); };
                OpenRow(0);
                list.SelectedItem = row;
                Complete(enabled.Task.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Contains(path, Assert.IsType<string>(share.ToolTip));
                list.SelectedItem = other;
                Assert.True(share.IsEnabled);
                list.SelectedItem = row;
                OpenRow(1);
                Assert.False(share.IsEnabled);
                Assert.DoesNotContain(path, Assert.IsType<string>(share.ToolTip));
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void MemoryOnlyFrameShadowsAnOlderDiskFileAndKeepsItsReviewUntilReplaced()
    {
        WithSource(other =>
        {
            bool enabled = CVFileReadCache.IsEnabled;
            string path = Path.ChangeExtension(other, ".cvraw");
            try
            {
                CVFileReadCache.IsEnabled = true;
                using CVCIEFile raw = new() { Version = 1, Cols = 64, Rows = 48, Bpp = 8, Channels = 1, Exp = [10], Data = new byte[64 * 48] };
                Assert.True(CVFileUtil.WriteCVRaw(path, raw));
                var disk = Assert.IsType<EvidenceFile>(EvidenceFile.Find(path));
                Assert.NotNull(disk.LastWriteTicks);
                Assert.Null(disk.CacheVersion);
                Array.Fill(raw.Data, (byte)47);
                Assert.True(CVFileUtil.WriteCVRaw(path, raw, CVFileSaveMode.MemoryOnly));
                var memory = Assert.IsType<EvidenceFile>(EvidenceFile.Find(path));
                Assert.Equal(disk.Length, memory.Length);
                Assert.NotNull(memory.CacheVersion);
                Assert.Null(memory.LastWriteTicks);

                Assert.Equal(memory, EvidenceFile.Find(path));

                Array.Fill(raw.Data, (byte)18);
                Assert.True(CVFileUtil.WriteCVRaw(path, raw, CVFileSaveMode.MemoryOnly));
                Assert.NotEqual(memory, EvidenceFile.Find(path));
                CVFileReadCache.Release();
                Assert.Equal(disk, EvidenceFile.Find(path));
            }
            finally
            {
                CVFileReadCache.Release();
                CVFileReadCache.IsEnabled = enabled;
                File.Delete(path);
            }
        });
    }

    [Fact]
    public void FilteredBatchSeparatesHistoricalErrorsNgAndRerunFailuresAndReplaysWithoutRecomputing()
    {
        WithSource(path =>
        {
            const string model = "White51_Station_A";
            string missing = Path.ChangeExtension(path, ".missing");
            int runs = 0;
            AlgorithmEvidenceWindow window = new(
            [
                new() { Id = 10, Model = model, SN = "Test-001", FlowStatus = FlowStatus.Failed, Msg = "corner_invalid", FileName = missing, SavedSourceImageFileName = path },
                new() { Id = 11, Model = model, SN = "Test-002", FlowStatus = FlowStatus.Completed, FileName = path, Result = false },
                new() { Id = 12, Model = model, SN = "Test-003", FlowStatus = FlowStatus.OverTime, FileName = missing, SavedResultImageFileName = path },
                new() { Id = 13, Model = model, SN = "Test-004", FlowStatus = FlowStatus.Completed, FileName = path },
                new() { Id = 14, Model = "White51_Station_B", FlowStatus = FlowStatus.Failed, FileName = path },
                new() { Id = 15, Model = "Black", FlowStatus = FlowStatus.Failed, FileName = path }
            ], algorithms:
            [
                new("test.first", "First", _ => { Interlocked.Increment(ref runs); return Success("test.first"); }),
                new("test.second", "Second", _ => runs == 2 ? throw new InvalidOperationException("unmatched") : Success("test.second"))
            ]);
            try
            {
                Complete(window.ResetAsync());
                var models = (ComboBox)window.FindName("ModelFilter");
                models.SelectedIndex = 1;
                Complete(window.ResetAsync());
                Complete(window.RunBatchAsync());
                Assert.Equal(3, runs);
                using var report = System.Text.Json.JsonDocument.Parse(window.SerializeReport());
                var samples = report.RootElement.GetProperty("Samples").EnumerateArray().ToArray();
                Assert.Equal([10, 11, 13], samples.Select(row => row.GetProperty("RecordId").GetInt32()));
                Assert.All(samples, row => Assert.Equal(2, row.GetProperty("Results").GetArrayLength()));
                Assert.Equal(12, Assert.Single(report.RootElement.GetProperty("Skipped").EnumerateArray()).GetProperty("RecordId").GetInt32());
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void UnreadableImagesTryTheUnmarkedBackupAndCannotStopTheRemainingBatch()
    {
        WithSource(path =>
        {
            string broken = Path.ChangeExtension(path, ".invalid");
            File.WriteAllText(broken, "not an image");
            int calls = 0;
            AlgorithmEvidenceWindow window = new(
            [
                new() { Id = 1, Model = "W51", FileName = broken, SavedSourceImageFileName = path },
                new() { Id = 2, Model = "W51", FileName = broken, SavedResultImageFileName = path },
                new() { Id = 3, Model = "W51", FileName = path }
            ], algorithms: [new("test.fallback", "Test", _ => { calls++; return Success("test.fallback"); })]);
            try
            {
                Task first = window.ResetAsync();
                Task last = window.ResetAsync();
                Complete(Task.WhenAll(first, last));
                Assert.Equal(path, window.CurrentSourcePath);
                Complete(window.RunBatchAsync());
                Assert.Equal(2, calls);
                Assert.Equal(path, window.CurrentSourcePath);
                using var report = System.Text.Json.JsonDocument.Parse(window.SerializeReport());
                var rows = report.RootElement.GetProperty("Samples").EnumerateArray().ToArray();
                Assert.Equal([1, 2, 3], rows.Select(row => row.GetProperty("RecordId").GetInt32()));
                Assert.True(rows[1].TryGetProperty("Error", out _));
            }
            finally { window.Close(); File.Delete(broken); }
        });
    }

    [Fact]
    public void StoppingABatchRetainsCompletedRowsAndDoesNotPublishTheInterruptedFrame()
    {
        WithSource(path =>
        {
            int runs = 0;
            AlgorithmEvidenceWindow? window = null;
            window = new AlgorithmEvidenceWindow(Enumerable.Range(1, 4).Select(id => new ProjectARVRReuslt { Id = id, Model = "W51", FileName = path }),
                algorithms: [new("test.stop", "Stop", _ =>
                {
                    if (Interlocked.Increment(ref runs) == 2)
                        window!.Dispatcher.Invoke(() => ((Button)window.FindName("StopButton")).RaiseEvent(new System.Windows.RoutedEventArgs(Button.ClickEvent)));
                    return Success("test.stop");
                })]);
            try
            {
                Complete(window.ResetAsync());
                Complete(window.RunBatchAsync());
                Assert.Equal(2, runs);
                using var report = System.Text.Json.JsonDocument.Parse(window.SerializeReport());
                Assert.Equal(1, Assert.Single(report.RootElement.GetProperty("Samples").EnumerateArray()).GetProperty("RecordId").GetInt32());
            }
            finally { window.Close(); }
        });
    }

    private static void WithSource(Action<string> action)
    {
        string path = Path.Combine(Path.GetTempPath(), $"ColorVision-Evidence-{Guid.NewGuid():N}.png");
        try
        {
            RunOnSimplifiedChineseStaThread(() =>
            {
                PngBitmapEncoder encoder = new();
                encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(2, 2, 96, 96, PixelFormats.Gray16, null, new ushort[] { 1, 2, 3, 4 }, 4)));
                using (FileStream stream = File.Create(path)) encoder.Save(stream);
                action(path);
            });
        }
        finally { File.Delete(path); }
    }

    // Independently selected files must not inherit a historical record's identity or upload its missing primary path.
    [Fact]
    public void SelectedFilesKeepTheirOwnProvenanceAndCanReturnToHistoricalSources()
    {
        string directory = Path.Combine(Path.GetTempPath(), "ColorVision-Evidence-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            RunOnSimplifiedChineseStaThread(() =>
            {
                string first = Path.Combine(directory, "first.png"), second = Path.Combine(directory, "second.png");
                foreach (string path in new[] { first, second })
                {
                    PngBitmapEncoder encoder = new();
                    encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(2, 2, 96, 96, PixelFormats.Gray16, null, new ushort[] { 1000, 2000, 3000, 4000 }, 4)));
                    using FileStream stream = File.Create(path);
                    encoder.Save(stream);
                }
                ProjectARVRReuslt historical = new() { Id = 12, Model = "W51", FileName = Path.Combine(directory, "removed.cvraw"), SavedSourceImageFileName = first };
                AlgorithmEvidenceWindow window = new([historical], algorithms: [new("test.selected", "Test", _ => Success("test.selected"))]);
                try
                {
                    Complete(window.SelectImagesAsync([second, second.ToUpperInvariant(), Path.Combine(directory, "missing.png"), first]));
                    Assert.Equal(second, window.CurrentSourcePath);
                    using (var unloadedReport = System.Text.Json.JsonDocument.Parse(window.SerializeReport()))
                        Assert.Empty(unloadedReport.RootElement.GetProperty("Samples").EnumerateArray());
                    Complete(window.RunCurrentAsync());
                    Complete(window.NavigateAsync(1));
                    Assert.Equal(first, window.CurrentSourcePath);
                    Complete(window.RunCurrentAsync());
                    using (var report = System.Text.Json.JsonDocument.Parse(window.SerializeReport()))
                    {
                        Assert.All(report.RootElement.GetProperty("Samples").EnumerateArray(), sample =>
                        {
                            Assert.Equal("SelectedFile", sample.GetProperty("SourceKind").GetString());
                            Assert.Equal(System.Text.Json.JsonValueKind.Null, sample.GetProperty("RecordId").ValueKind);
                        });
                        Assert.Equal(Path.Combine(directory, "missing.png"), report.RootElement.GetProperty("SkippedFiles")[0].GetProperty("ImagePath").GetString());
                    }
                    Assert.Equal(Path.Combine(directory, "removed.cvraw"), historical.FileName);
                }
                finally { window.Close(); }
            });
        }
        finally
        {
            foreach (string file in Directory.EnumerateFiles(directory)) File.Delete(file);
            Directory.Delete(directory);
        }
    }

    private static void RunOnSimplifiedChineseStaThread(Action action)
    {
        ArvrDrawingOverlayCompatibilityTests.RunOnStaThread(() =>
        {
            CultureInfo previous = CultureInfo.CurrentUICulture;
            try
            {
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("zh-CN");
                action();
            }
            finally { CultureInfo.CurrentUICulture = previous; }
        });
    }

    private static void Complete(Task task)
    {
        DispatcherFrame frame = new();
        _ = task.ContinueWith(_ => Dispatcher.CurrentDispatcher.BeginInvoke(() => frame.Continue = false),
            CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.FromCurrentSynchronizationContext());
        Dispatcher.PushFrame(frame);
        task.GetAwaiter().GetResult();
    }
}
