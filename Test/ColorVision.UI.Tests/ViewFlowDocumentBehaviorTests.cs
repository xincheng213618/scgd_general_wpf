#pragma warning disable CA1707
using ColorVision.Engine.FlowProcessing;
using ColorVision.Engine.FlowProcessing.Editor;
using ColorVision.Engine.Templates.Flow;
using ST.Library.UI.NodeEditor;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public class ViewFlowDocumentBehaviorTests
{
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
                    Assert.Equal(draft, File.ReadAllBytes(copy));
                    Assert.Contains(Path.GetFileName(copy), window.Title);
                }
                else
                {
                    if (choice == "cancel") Assert.False(SaveDraft());
                    else Assert.ThrowsAny<IOException>(() => SaveDraft());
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
                Assert.False(view.FlowEngineControl.IsRunning);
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
}
