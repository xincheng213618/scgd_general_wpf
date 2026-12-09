#pragma warning disable CA1707
using ColorVision.Database;
using ColorVision.Engine.FlowProcessing;
using ColorVision.Engine.FlowProcessing.Editor;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.Engine.Templates.Flow;
using ColorVision.Engine.Templates.Flow.Versioning;
using ColorVision.Solution.Editor;
using ColorVision.UI;
using ST.Library.UI.NodeEditor;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public class ViewFlowDocumentBehaviorTests
{
    [Fact]
    public void RefreshStandaloneTemplateReplacesDraftWithTheLatestSavedCanvas()
    {
        WithStandaloneWindow(window =>
        {
            var storage = new LocalFlowTemplateStorage(new LocalTemplateStore(
                Path.Combine(Environments.DirAppData, $"standalone-refresh-{Guid.NewGuid():N}.db")));
            var original = new FlowParam { Name = "Refresh template", DataBase64 = Convert.ToBase64String(CreateCanvas("Original")) };
            storage.Save(original);
            ViewFlow view = window.View;
            view.LoadStandaloneFlowParam(original, true);
            view.STNodeEditorMain.Nodes[0].Title = "Unsaved draft";
            Assert.True(view.STNodeEditorMain.IsModified);

            FlowParam saved = storage.Read(original.Id);
            saved.DataBase64 = Convert.ToBase64String(CreateCanvas("Saved elsewhere"));
            storage.Save(saved);

            view.RefreshCommand.Execute(null);

            Assert.Equal("Saved elsewhere", view.STNodeEditorMain.Nodes[0].Title);
            Assert.Equal(saved.LoadedContentHash, GetField(view, "_documentLoadedContentHash"));
            Assert.False(view.STNodeEditorMain.IsModified);
            Assert.False(view.STNodeEditorMain.CanUndo);
        });
    }

    [Fact]
    public void RefreshStandaloneFileReplacesDraftWithTheLatestSavedCanvas()
    {
        WithStandaloneWindow(window =>
        {
            string path = Path.Combine(Environments.DirAppData, $"standalone-refresh-{Guid.NewGuid():N}.stn");
            File.WriteAllBytes(path, CreateCanvas("Original"));
            ViewFlow view = window.View;
            view.LoadStandaloneFile(path);
            view.STNodeEditorMain.Nodes[0].Title = "Unsaved draft";
            Assert.True(view.STNodeEditorMain.IsModified);

            byte[] saved = CreateCanvas("Saved elsewhere");
            File.WriteAllBytes(path, saved);
            view.RefreshCommand.Execute(null);

            Assert.Equal("Saved elsewhere", view.STNodeEditorMain.Nodes[0].Title);
            Assert.Equal(saved, File.ReadAllBytes(path));
            Assert.Equal(FlowSemanticHash.ComputeBinaryHash(saved), GetField(view, "_standaloneFileContentHash"));
            Assert.False(view.STNodeEditorMain.IsModified);
            Assert.False(view.STNodeEditorMain.CanUndo);
        });
    }

    [Fact]
    public void ConfirmedStandaloneVersionRestoreReplacesDirtyCanvasAndRepeatParameters()
    {
        WithStandaloneWindow(window =>
        {
            ViewFlow view = window.View;
            var param = new FlowParam { Name = "Repeat history", FlowKey = "flow:standalone-repeat", DataBase64 = Convert.ToBase64String(CreateCanvas("Old canvas")) };
            view.LoadStandaloneFlowParam(param, true);
            view.STNodeEditorMain.Nodes[0].Title = "Unsaved draft";
            Assert.True(view.STNodeEditorMain.IsModified);

            using var historical = new STNodeEditor();
            var node = new LocalSmuNode();
            node.Create();
            historical.Nodes.Add(node);
            node.SetRepeatRegion("standalone-repeat", 3, 1);
            node.SetRepeatParameterValues(new Dictionary<string, double[]>
            {
                [nameof(LocalSmuNode.MeasureValue)] = [-1.2, -1.3, -1.4],
            });
            byte[] restoredCanvas = historical.GetCanvasData();
            param.DataBase64 = Convert.ToBase64String(restoredCanvas);
            param.LoadedContentHash = FlowSemanticHash.ComputeBinaryHash(restoredCanvas);
            PumpUntil(view.ReloadRestoredVersionAsync(param));

            LocalSmuNode loaded = Assert.Single(view.STNodeEditorMain.Nodes.OfType<LocalSmuNode>());
            Assert.Equal("standalone-repeat", loaded.RepeatRegionId);
            Assert.Equal(3, loaded.RepeatCount);
            Assert.Equal(new double[] { -1.2, -1.3, -1.4 }, loaded.RepeatParameterValues[nameof(LocalSmuNode.MeasureValue)]);
            Assert.Single(view.STNodeEditorMain.GetNodeGroups());
            Assert.Equal(param.LoadedContentHash, GetField(view, "_documentLoadedContentHash"));
            Assert.False(view.STNodeEditorMain.IsModified);
            Assert.False(view.STNodeEditorMain.CanUndo);
        });
    }

    [Fact]
    public void StandaloneKeepsFailureSummaryAndFlowAnalysisShortcut()
    {
        WithStandaloneWindow(window =>
        {
            ViewFlow view = window.View;
            const string summary = "Flow failed on the device node";
            view.ShowExecutionSummary(summary);

            Assert.Equal(summary, view.logTextBox.Text);
            Assert.NotNull(view.FindName("ExecutionAnalysisButton"));
            Assert.Null(view.FindName("FlowResultManagementButton"));
            Assert.Null(view.FindName("ErrorNodeDetailsButton"));
        });
    }

    [Theory]
    [InlineData(false, "missing-file")]
    [InlineData(false, "corrupt-file")]
    [InlineData(false, "corrupt-package")]
    [InlineData(true, "bad-base64")]
    [InlineData(true, "corrupt-template")]
    [InlineData(true, "corrupt-file")]
    public void FailedStandaloneOpenPreservesDocumentIdentityDirtyStateAndHistory(bool originalIsTemplate, string failure)
    {
        WithStandaloneWindow(window =>
        {
            ViewFlow view = window.View;
            STNodeEditor editor = view.STNodeEditorMain;
            string originalPath = Path.Combine(Path.GetTempPath(), $"flow-original-{Guid.NewGuid():N}.stn");
            string brokenPath = Path.Combine(Path.GetTempPath(), $"flow-broken-{Guid.NewGuid():N}{(failure == "corrupt-package" ? ".cvflow" : ".stn")}");
            try
            {
                byte[] validCanvas = CreateCanvas("Original");
                File.WriteAllBytes(originalPath, validCanvas);
                if (originalIsTemplate)
                    view.LoadStandaloneFlowParam(new FlowParam { Name = "Original template", DataBase64 = Convert.ToBase64String(validCanvas) }, true);
                else
                    view.LoadStandaloneFile(originalPath);

                STNode original = Assert.Single(editor.Nodes.Cast<STNode>());
                editor.ExecuteEditTransaction("Rename", () => original.Title = "Unsaved original");
                var extra = new STNodeHub();
                extra.Create();
                editor.Nodes.Add(extra);
                editor.Undo();
                Assert.True(editor.IsModified);
                Assert.True(editor.CanUndo);
                Assert.True(editor.CanRedo);
                var undoHistory = editor.UndoHistory.ToArray();
                var redoHistory = editor.RedoHistory.ToArray();
                byte[] currentCanvas = editor.GetCanvasData();
                string title = window.Title;
                string[] identityFields = ["_standaloneFlowParam", "_standaloneFilePath", "_standaloneFileContentHash", "_standaloneDocumentName", "_saveStandaloneFlowParam", "_documentLoadedContentHash", "_standaloneStartNodeName"];
                var identity = identityFields.ToDictionary(name => name, name => GetField(view, name));

                // Choosing Discard authorizes replacement; a failed target must still leave this document intact.
                Assert.True(FlowDocumentReplacementGuard.Confirm(editor.IsModified, () => MessageBoxResult.No, () => throw new InvalidOperationException()));
                byte[] corruptCanvas = validCanvas[..^4];
                if (failure != "missing-file")
                    File.WriteAllBytes(brokenPath, corruptCanvas);
                if (failure is "bad-base64" or "corrupt-template")
                {
                    var invalid = new FlowParam
                    {
                        Name = "Broken template",
                        DataBase64 = failure == "bad-base64" ? "invalid base64" : Convert.ToBase64String(corruptCanvas)
                    };
                    Assert.ThrowsAny<Exception>(() => view.LoadStandaloneFlowParam(invalid, false));
                }
                else
                {
                    Assert.ThrowsAny<Exception>(() => view.LoadStandaloneFile(brokenPath));
                }

                Assert.Same(original, Assert.Single(editor.Nodes.Cast<STNode>()));
                Assert.Equal(currentCanvas, editor.GetCanvasData());
                Assert.Equal(title, window.Title);
                foreach (string field in identityFields)
                    Assert.Equal(identity[field], GetField(view, field));
                Assert.True(editor.IsModified);
                Assert.Equal(undoHistory, editor.UndoHistory);
                Assert.Equal(redoHistory, editor.RedoHistory);
                editor.Redo();
                Assert.Contains(extra, editor.Nodes.Cast<STNode>());
                editor.Undo();
                editor.Undo();
                Assert.Equal("Original", original.Title);
                Assert.False(editor.IsModified);
            }
            finally
            {
                File.Delete(originalPath);
                File.Delete(brokenPath);
            }
        });
    }

    [Fact]
    public void FailedOpenKeepsOldNodeEventsAndSuccessfulOpenDetachesThem()
    {
        WithStandaloneWindow(window =>
        {
            ViewFlow view = window.View;
            var previousNode = new FlowEngineLib.End.CVEndNode();
            previousNode.Create();
            view.STNodeEditorMain.Nodes.Add(previousNode);
            object session = GetField(view, "_executionSession")!;
            session.GetType().GetMethod("AttachExecutionNodeEvents", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(session, null);
            var runHandler = previousNode.nodeRunEvent;
            var endHandler = previousNode.nodeEndEvent;
            Assert.NotNull(runHandler);
            Assert.NotNull(endHandler);

            const string oldSummary = "Previous document failed";
            const BindingFlags sessionMembers = BindingFlags.Instance | BindingFlags.NonPublic;
            Type sessionType = session.GetType();
            long generation = (long)sessionType.GetField("_executionGeneration", sessionMembers)!.GetValue(session)!;
            view.ShowExecutionSummary(oldSummary);
            Assert.False(view.IsExecutionActive);

            byte[] canvas = CreateCanvas("Replacement");
            Assert.ThrowsAny<Exception>(() => view.LoadStandaloneFlowParam(new FlowParam
            {
                Name = "Broken",
                DataBase64 = Convert.ToBase64String(canvas[..^4])
            }, false));
            Assert.Equal(runHandler, previousNode.nodeRunEvent);
            Assert.Equal(endHandler, previousNode.nodeEndEvent);
            Assert.Equal(generation, (long)sessionType.GetField("_executionGeneration", sessionMembers)!.GetValue(session)!);
            Assert.Equal(oldSummary, view.logTextBox.Text);

            view.LoadStandaloneFlowParam(new FlowParam { Name = "Replacement", DataBase64 = Convert.ToBase64String(canvas) }, false);
            Assert.Null(previousNode.nodeRunEvent);
            Assert.Null(previousNode.nodeEndEvent);
            Assert.DoesNotContain(previousNode, view.STNodeEditorMain.Nodes.Cast<STNode>());
            Assert.Equal("Replacement", Assert.Single(view.STNodeEditorMain.Nodes.Cast<STNode>()).Title);
            Assert.Equal(string.Empty, view.logTextBox.Text);
        });
    }

    [Fact]
    public void SuccessfulStandaloneReloadAndReplacementCommitTheirOwnIdentity()
    {
        WithStandaloneWindow(window =>
        {
            ViewFlow view = window.View;
            string path = Path.Combine(Path.GetTempPath(), $"flow-reload-{Guid.NewGuid():N}.stn");
            try
            {
                byte[] savedFile = CreateCanvas("Saved file");
                File.WriteAllBytes(path, savedFile);
                view.LoadStandaloneFile(path);
                STNode original = Assert.Single(view.STNodeEditorMain.Nodes.Cast<STNode>());
                original.Title = "Unsaved title";
                Assert.True(view.STNodeEditorMain.IsModified);
                view.LoadStandaloneFile(path);
                Assert.Equal("Saved file", Assert.Single(view.STNodeEditorMain.Nodes.Cast<STNode>()).Title);
                Assert.False(view.STNodeEditorMain.IsModified);
                Assert.False(view.STNodeEditorMain.CanUndo);

                var template = new FlowParam { Name = "Replacement template", DataBase64 = Convert.ToBase64String(CreateCanvas("Template node")) };
                view.LoadStandaloneFlowParam(template, true);
                Assert.Same(template, GetField(view, "_standaloneFlowParam"));
                Assert.Null(GetField(view, "_standaloneFilePath"));
                Assert.Null(GetField(view, "_standaloneFileContentHash"));
                Assert.Equal(true, GetField(view, "_saveStandaloneFlowParam"));
                Assert.Equal("Template node", Assert.Single(view.STNodeEditorMain.Nodes.Cast<STNode>()).Title);
                Assert.Contains(template.Name, window.Title);
                Assert.False(view.STNodeEditorMain.IsModified);
                Assert.False(view.STNodeEditorMain.CanUndo);

                view.LoadStandaloneFile(path);
                Assert.Null(GetField(view, "_standaloneFlowParam"));
                Assert.Equal(path, GetField(view, "_standaloneFilePath"));
                Assert.Equal(FlowSemanticHash.ComputeBinaryHash(savedFile), GetField(view, "_standaloneFileContentHash"));
                Assert.Equal(false, GetField(view, "_saveStandaloneFlowParam"));
                Assert.Null(GetField(view, "_documentLoadedContentHash"));
                Assert.Contains(Path.GetFileName(path), window.Title);
            }
            finally { File.Delete(path); }
        });
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("copy")]
    [InlineData("existing-target")]
    public void StandaloneSaveConflictCanKeepTheDraftOrBindItToANewCopy(string choice)
    {
        WithStandaloneWindow(window =>
        {
            ViewFlow view = window.View;
            string path = Path.Combine(Path.GetTempPath(), $"flow-conflict-{Guid.NewGuid():N}.stn");
            string copy = Path.Combine(Path.GetTempPath(), $"flow-copy-{Guid.NewGuid():N}.stn");
            try
            {
                File.WriteAllBytes(path, CreateCanvas("Original"));
                view.LoadStandaloneFile(path);
                string? baseline = (string?)GetField(view, "_standaloneFileContentHash");
                view.STNodeEditorMain.Nodes[0].Title = "Draft";
                byte[] draft = view.STNodeEditorMain.GetCanvasData();
                byte[] otherSave = CreateCanvas("Saved elsewhere");
                File.WriteAllBytes(path, otherSave);

                bool SaveDraft() => view.TrySaveStandaloneFile(draft,
                    () => throw new InvalidOperationException("The document already has a file target."),
                    source =>
                    {
                        Assert.Equal(path, source);
                        return choice == "cancel" ? null : choice == "copy" ? copy : path;
                    });

                if (choice == "copy")
                {
                    Assert.True(SaveDraft());
                    Assert.Equal(copy, GetField(view, "_standaloneFilePath"));
                    Assert.Equal(FlowSemanticHash.ComputeBinaryHash(draft), GetField(view, "_standaloneFileContentHash"));
                    Assert.Equal(draft, File.ReadAllBytes(copy));
                    Assert.Contains(Path.GetFileName(copy), window.Title);
                }
                else
                {
                    if (choice == "cancel") Assert.False(SaveDraft());
                    else Assert.ThrowsAny<IOException>(() => SaveDraft());
                    Assert.Equal(path, GetField(view, "_standaloneFilePath"));
                    Assert.Equal(baseline, GetField(view, "_standaloneFileContentHash"));
                    Assert.True(view.STNodeEditorMain.IsModified);
                    Assert.Equal(draft, view.STNodeEditorMain.GetCanvasData());
                    Assert.False(File.Exists(copy));
                }

                Assert.Equal(otherSave, File.ReadAllBytes(path));
            }
            finally
            {
                File.Delete(path);
                File.Delete(copy);
            }
        });
    }

    [Theory]
    [InlineData("invalid-stn", false)]
    [InlineData("invalid-stn", true)]
    [InlineData("corrupt-zip", false)]
    [InlineData("corrupt-zip", true)]
    [InlineData("missing-canvas", false)]
    public void InvalidStandaloneFileReturnsItsFailureWithoutLeavingAWindow(string input, bool explicitEditor)
    {
        WithStandaloneWindow(_ =>
        {
            string extension = input == "invalid-stn" ? ".stn" : ".cvflow";
            string path = Path.Combine(Path.GetTempPath(), $"flow-open-invalid-{Guid.NewGuid():N}{extension}");
            FlowEngineToolWindow[] previous = GetStandaloneWindows();
            try
            {
                string expectedError;
                if (input == "invalid-stn")
                {
                    File.WriteAllBytes(path, new byte[5]);
                    expectedError = "无法识别的文件类型";
                }
                else if (input == "corrupt-zip")
                {
                    File.WriteAllBytes(path, [80, 75, 3, 4, 0]);
                    expectedError = Assert.Throws<InvalidDataException>(() => FlowPackageHelper.ImportFlowPackage(path)).Message;
                }
                else
                {
                    using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
                        archive.CreateEntry("readme.txt");
                    expectedError = "流程包缺少 flow.stn。";
                }

                ResourceOpenResult result = OpenStandaloneResource(path, explicitEditor);

                Assert.Equal(ResourceOpenKind.File, result.Kind);
                Assert.False(result.Succeeded);
                Assert.False(result.Canceled);
                if (explicitEditor)
                {
                    Assert.Contains(Path.GetFileName(path), result.ErrorMessage);
                    Assert.Contains(expectedError, result.ErrorMessage);
                }
                else Assert.Equal(expectedError, result.ErrorMessage);
                Assert.Equal(previous, GetStandaloneWindows());
            }
            finally
            {
                foreach (FlowEngineToolWindow window in GetStandaloneWindows().Except(previous))
                    window.Close();
                File.Delete(path);
            }
        });
    }

    [Theory]
    [InlineData("stn", false)]
    [InlineData("cvflow", false)]
    [InlineData("cvflow", true)]
    [InlineData("legacy-cvflow", false)]
    public void ValidStandaloneFileOpensOneWindowWithItsLoadedCanvas(string input, bool explicitEditor)
    {
        WithStandaloneWindow(_ =>
        {
            string extension = input == "stn" ? ".stn" : ".cvflow";
            string path = Path.Combine(Path.GetTempPath(), $"flow-open-valid-{Guid.NewGuid():N}{extension}");
            FlowEngineToolWindow[] previous = GetStandaloneWindows();
            try
            {
                byte[] canvas = CreateCanvas("Opened from file");
                if (input == "cvflow")
                {
                    using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
                    using var entry = archive.CreateEntry("flow.stn").Open();
                    entry.Write(canvas);
                }
                else File.WriteAllBytes(path, canvas);

                ResourceOpenResult result = OpenStandaloneResource(path, explicitEditor);

                Assert.True(result.Succeeded, result.ErrorMessage);
                FlowEngineToolWindow opened = Assert.Single(GetStandaloneWindows().Except(previous));
                Assert.True(opened.IsVisible);
                Assert.Equal("Opened from file", Assert.Single(opened.View.STNodeEditorMain.Nodes.Cast<STNode>()).Title);
                Assert.Equal(input == "cvflow" ? null : path, GetField(opened.View, "_standaloneFilePath"));
            }
            finally
            {
                foreach (FlowEngineToolWindow window in GetStandaloneWindows().Except(previous))
                    window.Close();
                File.Delete(path);
            }
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void StandaloneFileOpensAcrossOwnerWindowInitializationStates(bool useShownOwner, bool createHandle)
    {
        WithStandaloneWindow(shown =>
        {
            Window owner = useShownOwner ? shown : new Window();
            if (createHandle) new WindowInteropHelper(owner).EnsureHandle();
            string path = Path.Combine(Path.GetTempPath(), $"flow-open-owner-{Guid.NewGuid():N}.stn");
            FlowEngineToolWindow[] previous = GetStandaloneWindows();
            try
            {
                File.WriteAllBytes(path, CreateCanvas("Opened during startup"));
                FlowEngineToolWindow.ShowFile(path, owner);

                FlowEngineToolWindow opened = Assert.Single(GetStandaloneWindows().Except(previous));
                Assert.True(opened.IsVisible);
                Assert.Equal("Opened during startup", Assert.Single(opened.View.STNodeEditorMain.Nodes.Cast<STNode>()).Title);
                Assert.Same(useShownOwner || createHandle ? owner : null, opened.Owner);
            }
            finally
            {
                foreach (FlowEngineToolWindow window in GetStandaloneWindows().Except(previous)) window.Close();
                if (!useShownOwner) owner.Close();
                File.Delete(path);
            }
        });
    }

    private static ResourceOpenResult OpenStandaloneResource(string path, bool explicitEditor)
    {
        if (explicitEditor) return ResourceOpenService.Instance.OpenWith(path, "colorvision.flow");
        Task<ResourceOpenResult> pending = ResourceOpenService.Instance.OpenAsync(path);
        PumpUntil(pending);
        return pending.GetAwaiter().GetResult();
    }

    private static FlowEngineToolWindow[] GetStandaloneWindows()
        => Application.Current.Windows.OfType<FlowEngineToolWindow>().ToArray();

    [Fact]
    public void StandaloneCloseKeepsTheEditorAliveUntilTheAcceptedRunSettles()
    {
        bool viewDisposedOnClose = false;
        WithStandaloneWindow(window =>
        {
            ViewFlow view = window.View;
            STNodeEditor editor = view.STNodeEditorMain;
            window.Closed += (_, _) => viewDisposedOnClose = IsViewDisposed(view);
            var node = new STNodeHub();
            node.Create();
            editor.Nodes.Add(node);
            editor.MarkSaved();

            FlowRunLifecycleGate lifecycle = GetRunLifecycle(view);
            using var cancellation = new CancellationTokenSource();
            const string serialNumber = "standalone-close";
            Assert.True(lifecycle.TryBegin(serialNumber, cancellation, engineIsRunning: false));
            try
            {
                Assert.False(view.FlowControl.IsFlowRun);
                Assert.True(view.IsExecutionActive);
                window.Close();
                Assert.True(window.IsVisible);
                Assert.False(IsViewDisposed(view));
                Assert.Same(node, Assert.Single(editor.Nodes.Cast<STNode>()));
                Assert.False(cancellation.IsCancellationRequested);

                Assert.True(view.StopFlowCommand.CanExecute(null));
                view.StopFlowCommand.Execute(null);
                Assert.True(cancellation.IsCancellationRequested);
                Assert.True(view.IsExecutionStopping);

                // Finalization can still own the view after the engine and cancellation source have retired.
                lifecycle.DetachCancellationSource(serialNumber, cancellation);
                window.Close();
                Assert.True(window.IsVisible);
                Assert.False(IsViewDisposed(view));
                Assert.True(view.IsExecutionActive);
            }
            finally { lifecycle.Complete(serialNumber); }

            Assert.False(view.IsExecutionActive);
        });
        Assert.True(viewDisposedOnClose);
    }

    [Fact]
    public void OwnerCloseRequestsStopAndDefersDisposalUntilTheAcceptedRunSettles()
    {
        WithStandaloneWindow(window =>
        {
            ViewFlow view = window.View;
            var owner = new Window { ShowActivated = false, Left = -10000, Top = -10000 };
            owner.Show();
            window.Owner = owner;
            bool childClosingRaised = false;
            window.Closing += (_, _) => childClosingRaised = true;
            FlowRunLifecycleGate lifecycle = GetRunLifecycle(view);
            using var cancellation = new CancellationTokenSource();
            const string serialNumber = "owner-close";
            try
            {
                Assert.True(lifecycle.TryBegin(serialNumber, cancellation, engineIsRunning: false));
                owner.Close();

                Assert.False(childClosingRaised);
                Assert.False(window.IsVisible);
                Assert.True(cancellation.IsCancellationRequested);
                Assert.True(view.IsExecutionActive);
                Assert.False(IsViewDisposed(view));
            }
            finally
            {
                lifecycle.Complete(serialNumber);
                if (owner.IsVisible) owner.Close();
            }

            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            PumpUntil(WaitForDisposalAsync());
            Assert.True(IsViewDisposed(view));

            async Task WaitForDisposalAsync()
            {
                while (!IsViewDisposed(view)) await Task.Delay(10, deadline.Token);
            }
        });
    }

    private static bool IsViewDisposed(ViewFlow view) => (bool)GetField(view, "_disposed")!;

    private static FlowRunLifecycleGate GetRunLifecycle(ViewFlow view)
    {
        object session = GetField(view, "_executionSession")!;
        return (FlowRunLifecycleGate)session.GetType()
            .GetField("_runLifecycle", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;
    }

    private static object? GetField(ViewFlow view, string name)
        => typeof(ViewFlow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(view);

    private static void PumpUntil(Task task)
    {
        if (!task.IsCompleted)
        {
            var frame = new DispatcherFrame();
            Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
            _ = task.ContinueWith(_ => dispatcher.BeginInvoke(new Action(() => frame.Continue = false)), TaskScheduler.Default);
            Dispatcher.PushFrame(frame);
        }
        task.GetAwaiter().GetResult();
    }

    private static byte[] CreateCanvas(string title)
    {
        using var editor = new STNodeEditor();
        var node = new STNodeHub { Title = title };
        node.Create();
        editor.Nodes.Add(node);
        return editor.GetCanvasData();
    }

    private static void WithStandaloneWindow(Action<FlowEngineToolWindow> test)
    {
        WpfTestHost.Invoke(() =>
        {
            var previous = ConfigService.Instance;
            TestEnvironment.SetConfig(new ConfigHandler());
            var theme = new ResourceDictionary { Source = new Uri("/ColorVision.Themes;component/Themes/Theme.xaml", UriKind.Relative) };
            Application.Current.Resources.MergedDictionaries.Add(theme);
            FlowEngineToolWindow? window = null;
            bool windowClosed = false;
            try
            {
                window = new FlowEngineToolWindow { ShowActivated = false, Left = -10000, Top = -10000 };
                window.Closed += (_, _) => windowClosed = true;
                window.Show();
                test(window);
            }
            finally
            {
                if (window != null && !windowClosed)
                {
                    window.View.STNodeEditorMain.MarkSaved();
                    window.Close();
                }
                Application.Current.Resources.MergedDictionaries.Remove(theme);
                TestEnvironment.SetConfig(previous);
            }
        });
    }

    [Fact]
    public void MissingTemplateOpensAnEmptyDocumentWithoutTemplateOperations()
    {
        WpfTestHost.Invoke(() =>
        {
            var previous = ConfigService.Instance;
            TestEnvironment.SetConfig(new ConfigHandler());
            var theme = new ResourceDictionary { Source = new Uri("/ColorVision.Themes;component/Themes/Theme.xaml", UriKind.Relative) };
            Application.Current.Resources.MergedDictionaries.Add(theme);
            FlowEngineToolWindow? window = null;
            try
            {
                window = new FlowEngineToolWindow(TemplateFlow.GetParamOrDefault(-1))
                {
                    ShowActivated = false,
                    Left = -10000,
                    Top = -10000,
                };
                window.Show();
                Assert.True(window.View.IsStandalone);
                Assert.Equal(0, window.View.STNodeEditorMain.Nodes.Count);
                Assert.Null(window.View.GetStandaloneExecutionTemplate());
                Assert.False(window.View.DeleteFlowCommand.CanExecute(null));
                Assert.False(window.View.VersionHistoryCommand.CanExecute(null));
                Assert.False(window.View.ExportFlowCommand.CanExecute(null));
            }
            finally
            {
                window?.Close();
                Application.Current.Resources.MergedDictionaries.Remove(theme);
                TestEnvironment.SetConfig(previous);
            }
        });
    }

    [Fact]
    public void DisplayFlowDoesNotExposeExecutionCommands()
    {
        Assert.Null(typeof(DisplayFlow).GetMethod("RunFlow"));
        Assert.Null(typeof(DisplayFlow).GetMethod("RunFlowAsync"));
        Assert.Null(typeof(DisplayFlow).GetMethod("RunFlowAndWaitAsync"));
        Assert.Null(typeof(DisplayFlow).GetMethod("StopFlow"));
        Assert.Null(typeof(DisplayFlow).GetMethod("Refresh"));
        Assert.Null(typeof(DisplayFlow).GetMethod("RefreshAsync"));
        Assert.NotNull(typeof(FlowEngineManager).GetMethod(nameof(FlowEngineManager.RunFlowAsync)));
    }

    [Fact]
    public void ExistingViewFlowDocumentMethodsKeepVoidReturnTypes()
    {
        Assert.Equal(
            typeof(void),
            typeof(ViewFlow).GetMethod(nameof(ViewFlow.Save), Type.EmptyTypes)!.ReturnType);
        Assert.Equal(
            typeof(void),
            typeof(ViewFlow).GetMethod(
                nameof(ViewFlow.OpenStandaloneFile),
                [typeof(string)])!.ReturnType);
        Assert.Equal(
            typeof(void),
            typeof(ViewFlow).GetMethod(
                nameof(ViewFlow.OpenStandaloneFlowParam),
                [typeof(FlowParam), typeof(bool)])!.ReturnType);
    }

    [Theory]
    [InlineData(true, 1, 0)]
    [InlineData(false, 0, 1)]
    public void NewCommandRoutesToOneDocumentAction(
        bool isStandalone,
        int expectedDocumentCalls,
        int expectedTemplateCalls)
    {
        int documentCalls = 0;
        int templateCalls = 0;

        FlowNewCommandRouter.Execute(
            isStandalone,
            () => documentCalls++,
            () => templateCalls++);

        Assert.Equal(expectedDocumentCalls, documentCalls);
        Assert.Equal(expectedTemplateCalls, templateCalls);
    }

    [Theory]
    [InlineData(MessageBoxResult.No, true, false)]
    [InlineData(MessageBoxResult.Cancel, false, false)]
    [InlineData(MessageBoxResult.Yes, true, true)]
    [InlineData(MessageBoxResult.Yes, false, false)]
    public void ModifiedDocumentReplacementHonorsDecisionAndSave(
        MessageBoxResult decision,
        bool expected,
        bool saveResult)
    {
        bool saveCalled = false;

        bool result = FlowDocumentReplacementGuard.Confirm(
            isModified: true,
            () => decision,
            () =>
            {
                saveCalled = true;
                return saveResult;
            });

        Assert.Equal(expected, result);
        Assert.Equal(
            decision == MessageBoxResult.Yes,
            saveCalled);
    }

    [Fact]
    public void CleanDocumentReplacementSkipsPromptAndSave()
    {
        bool result = FlowDocumentReplacementGuard.Confirm(
            isModified: false,
            () => throw new InvalidOperationException(),
            () => throw new InvalidOperationException());

        Assert.True(result);
    }
}
