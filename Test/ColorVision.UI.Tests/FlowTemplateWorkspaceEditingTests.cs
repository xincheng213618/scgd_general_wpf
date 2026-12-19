using ColorVision.Database;
using ColorVision.Engine.FlowProcessing;
using ColorVision.Engine.FlowProcessing.Editor;
using ColorVision.Engine.Services.RC;
using ColorVision.Engine.Templates;
using ColorVision.Engine.Templates.Flow;
using ColorVision.Engine.Templates.Flow.Versioning;
using ColorVision.Engine.FlowProcessing.Nodes;
using ColorVision.UI.Views;
using ST.Library.UI.NodeEditor;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class FlowTemplateWorkspaceEditingTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void WorkspaceDeletesOnlyTheConfirmedFlowWhenOtherTemplatesAreMarked(int markedCount)
    {
        string path = Path.Combine(Path.GetTempPath(), "ColorVision-workspace-delete-tests", Guid.NewGuid().ToString("N"), "local.db");
        var storage = new LocalFlowTemplateStorage(new LocalTemplateStore(path));
        WithFixture(fixture =>
        {
            foreach (var template in new[] { fixture.A, fixture.B, fixture.C })
                storage.Save(new FlowParam { Name = template.Key, DataBase64 = template.Value.DataBase64 });

            fixture.Manager.CreateFlowTemplate().Load();
            TemplateModel<FlowParam> confirmed = TemplateFlow.Params.Single(template => template.Key == "A");
            var load = fixture.View.SelectFlowTemplateAsync(confirmed, replacementMode: FlowWorkspaceReplacementMode.AlreadyConfirmed);
            PumpUntil(load);
            Assert.NotNull(load.Result.Snapshot);
            var marked = TemplateFlow.Params.Where(template => template != confirmed).Take(markedCount).ToArray();
            foreach (var template in marked) template.IsSelected = true;

            PumpUntil(fixture.View.DeleteFlowAsync(name =>
            {
                Assert.Equal("A", name);
                return true;
            }));

            Assert.Equal(new[] { "B", "C" }, storage.Load().Select(flow => flow.Name));
            Assert.All(marked, template => Assert.True(template.IsSelected));
        }, associateInitialTemplate: false, createFlowTemplate: () => new TemplateFlow(storage, () => false,
            () => throw new InvalidOperationException("This workflow test must not open MySQL.")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RefreshAfterConcurrentStorageEditDiscardsTheDraftOnToolbarReloadOrConfirmation(bool useToolbar)
    {
        WithSavedCameraFlow((fixture, storage, template) =>
        {
            var camera = Assert.Single(fixture.Editor.Nodes.OfType<LocalCameraNode>());
            string baseline = Assert.IsType<string>(fixture.DocumentBaseline);
            FlowParam latest = storage.Read(template.Id);
            using (var anotherEditor = new STNodeEditor())
            {
                anotherEditor.LoadCanvas(Convert.FromBase64String(latest.DataBase64));
                Assert.Single(anotherEditor.Nodes.OfType<LocalCameraNode>()).ExpTime = 30;
                latest.DataBase64 = Convert.ToBase64String(anotherEditor.GetCanvasData());
            }
            storage.Save(latest);

            fixture.Editor.ExecuteEditTransaction("Change the draft exposure", () => camera.ExpTime = 35);
            FlowParam staleDraft = storage.Read(template.Id);
            staleDraft.DataBase64 = Convert.ToBase64String(fixture.Editor.GetCanvasData());
            var conflict = Assert.Throws<FlowTemplateConcurrencyException>(() =>
                storage.Save(staleDraft, new FlowTemplateSaveCondition(baseline)));
            Assert.Equal(latest.LoadedContentHash, conflict.ActualHash);
            Assert.Equal(latest.LoadedContentHash, storage.Read(template.Id).LoadedContentHash);

            Assert.Equal(baseline, RefreshSavedFlow(fixture).LoadedContentHash);
            Assert.Equal(baseline, fixture.DocumentBaseline);
            Assert.Same(camera, Assert.Single(fixture.Editor.Nodes.OfType<LocalCameraNode>()));
            Assert.Equal(35f, camera.ExpTime);
            Assert.True(fixture.Editor.IsModified);

            fixture.Confirm = () => !useToolbar;
            Assert.Equal(latest.LoadedContentHash, RefreshSavedFlow(fixture, useToolbar).LoadedContentHash);
            Assert.Equal(latest.LoadedContentHash, fixture.DocumentBaseline);
            camera = Assert.Single(fixture.Editor.Nodes.OfType<LocalCameraNode>());
            Assert.Equal(30f, camera.ExpTime);
            Assert.False(fixture.Editor.IsModified);
            Assert.Equal(useToolbar ? 1 : 2, fixture.ConfirmCalls);
            Assert.Equal(latest.LoadedContentHash, storage.Read(template.Id).LoadedContentHash);

            fixture.Editor.ExecuteEditTransaction("Change exposure after reloading", () => camera.ExpTime = 40);
            Assert.True(fixture.View.TrySave());
            FlowParam saved = storage.Read(template.Id);
            Assert.NotEqual(latest.LoadedContentHash, saved.LoadedContentHash);
            Assert.Equal(saved.LoadedContentHash, fixture.DocumentBaseline);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HistoricalRepeatRestoreReplacesCanvasWithoutSavingDraftAgain(bool dirty)
    {
        WithFixture(fixture =>
        {
            using var historical = new STNodeEditor();
            var node = new LocalSmuNode();
            node.Create();
            historical.Nodes.Add(node);
            node.SetRepeatRegion("restored-repeat", 3, 1);
            node.SetRepeatParameterValues(new Dictionary<string, double[]>
            {
                [nameof(LocalSmuNode.MeasureValue)] = [-1.2, -1.3, -1.4],
            });
            fixture.A.Value.FlowKey = "flow:restored-repeat";
            if (dirty) fixture.MakeDirty();
            var revision = new FlowRevision
            {
                FlowKey = fixture.A.Value.FlowKey,
                Revision = 5,
                FullSnapshot = historical.GetCanvasData(),
            };
            var restore = new FlowVersionRestoreService((param, _) =>
            {
                param.LoadedContentHash = FlowSemanticHash.ComputeBinaryHash(revision.FullSnapshot);
                param.TemplateRevision = 6;
            });
            Assert.True(restore.Restore(new FlowVersionRestoreRequest(fixture.A.Value, revision, null)).Succeeded);

            PumpUntil(fixture.View.ReloadRestoredVersionAsync(fixture.A.Value));

            LocalSmuNode loaded = Assert.Single(fixture.Editor.Nodes.OfType<LocalSmuNode>());
            Assert.Single(fixture.Editor.GetNodeGroups());
            Assert.Equal("restored-repeat", loaded.RepeatRegionId);
            Assert.Equal(3, loaded.RepeatCount);
            Assert.Equal(new double[] { -1.2, -1.3, -1.4 }, loaded.RepeatParameterValues[nameof(LocalSmuNode.MeasureValue)]);
            Assert.Equal(0, fixture.ConfirmCalls);
            Assert.Equal(fixture.A.Value.LoadedContentHash, fixture.DocumentBaseline);
            Assert.False(fixture.Editor.IsModified);
            Assert.False(fixture.Editor.CanUndo);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnavailableLocalSelectionDoesNotImplicitlySwitchToAnotherFlow(bool alreadyLoaded)
    {
        string path = Path.Combine(Path.GetTempPath(), "ColorVision-workspace-unavailable-tests", Guid.NewGuid().ToString("N"), "local.db");
        var documents = new LocalTemplateStore(path);
        var storage = new LocalFlowTemplateStorage(documents);
        WithFixture(fixture =>
        {
            var damaged = new FlowParam { Name = "Damaged flow", DataBase64 = fixture.A.Value.DataBase64 };
            var healthy = new FlowParam { Name = "Healthy flow", DataBase64 = fixture.B.Value.DataBase64 };
            storage.Save(damaged);
            storage.Save(healthy);
            TemplateFlow templates = fixture.Manager.CreateFlowTemplate();
            templates.Load();

            FlowTemplateExecutionSnapshot? previous = null;
            if (alreadyLoaded)
            {
                var load = fixture.Controller.SelectFlowTemplateAsync(
                    TemplateFlow.Params[0], allowEmptyFlow: true, replacementMode: FlowWorkspaceReplacementMode.AlreadyConfirmed);
                PumpUntil(load);
                previous = Assert.IsType<FlowTemplateExecutionSnapshot>(load.Result.Snapshot);
            }

            FlowEngineConfig.Instance.LastSelectFlow = damaged.Id;
            documents.Save("flow", -damaged.Id - 1, damaged.Name, 99, "{}");
            templates.Load();
            var available = Assert.Single(TemplateFlow.Params);
            Assert.Equal(healthy.Id, available.Id);

            if (alreadyLoaded)
            {
                Assert.False(fixture.Controller.IsCurrentExecutionSnapshot(previous!));
                PumpUntil(fixture.Controller.ReconcileTemplatesAsync());
            }
            else
            {
                fixture.Controller.InitializeSelection();
            }

            Assert.Null(fixture.Manager.SelectedFlowParam);
            Assert.Equal(-1, fixture.Manager.TemplateFlowParamsIndex);
            Assert.Equal(damaged.Id, FlowEngineConfig.Instance.LastSelectFlow);
            var failed = fixture.Controller.WaitForExecutionSnapshotAsync();
            PumpUntil(failed);
            Assert.Null(failed.Result.Snapshot);
            Assert.False(string.IsNullOrWhiteSpace(failed.Result.FailureReason));

            var explicitSelection = fixture.Controller.SelectFlowTemplateAsync(
                available, allowEmptyFlow: true, replacementMode: FlowWorkspaceReplacementMode.AlreadyConfirmed);
            PumpUntil(explicitSelection);
            Assert.Equal(healthy.Id, explicitSelection.Result.Snapshot!.TemplateId);
        }, associateInitialTemplate: false, createFlowTemplate: () => new TemplateFlow(storage, () => false,
            () => throw new InvalidOperationException("This workflow test must not open MySQL.")));
    }

    private static void WithSavedCameraFlow(Action<WorkspaceFixture, LocalFlowTemplateStorage, TemplateModel<FlowParam>> test)
    {
        string path = Path.Combine(Path.GetTempPath(), "ColorVision-workspace-refresh-tests", Guid.NewGuid().ToString("N"), "local.db");
        var storage = new LocalFlowTemplateStorage(new LocalTemplateStore(path));
        WithFixture(fixture =>
        {
            TemplateFlow templateFlow = fixture.Manager.CreateFlowTemplate();
            templateFlow.Load();
            Assert.True(templateFlow.ApplyCreatePreset("flow-camera-capture"));
            templateFlow.Create("Camera_Capture1");
            TemplateModel<FlowParam> template = Assert.Single(TemplateFlow.Params);
            var selection = fixture.View.SelectFlowTemplateAsync(template, replacementMode: FlowWorkspaceReplacementMode.AlreadyConfirmed);
            PumpUntil(selection);
            Assert.NotNull(selection.Result.Snapshot);
            Assert.True(FlowValidator.TryValidate(fixture.Editor, out string validationError, out _), validationError);
            test(fixture, storage, template);
        }, associateInitialTemplate: false, createFlowTemplate: () => new TemplateFlow(storage, () => false,
            () => throw new InvalidOperationException("This workflow test must not open MySQL.")));
    }

    private static FlowTemplateExecutionSnapshot RefreshSavedFlow(WorkspaceFixture fixture, bool useToolbar = false)
    {
        if (useToolbar)
            fixture.View.RefreshCommand.Execute(null);
        else
            fixture.View.Refresh();
        var refreshed = fixture.Controller.WaitForExecutionSnapshotAsync();
        PumpUntil(refreshed);
        return Assert.IsType<FlowTemplateExecutionSnapshot>(refreshed.Result.Snapshot);
    }

    private static void WithFixture(Action<WorkspaceFixture> test, bool associateInitialTemplate = true, Func<TemplateFlow>? createFlowTemplate = null)
    {
        WpfTestHost.Invoke(() =>
        {
            var previousConfig = ConfigService.Instance;
            var previousTemplates = TemplateFlow.Params;
            TestEnvironment.SetConfig(new ConfigHandler { IsAutoSave = false });
            TemplateFlow.Params = [];
            FlowEngineConfig.Instance.TemplateFlowParamsIndex = -1;
            var theme = new ResourceDictionary { Source = new Uri("/ColorVision.Themes;component/Themes/Theme.xaml", UriKind.Relative) };
            Application.Current.Resources.MergedDictionaries.Add(theme);
            try
            {
                Assert.False(MySqlSetting.IsConnect);
                Assert.Null(ReadField(MqttRCService.GetInstance(), "Token"));
                using var fixture = new WorkspaceFixture(associateInitialTemplate, createFlowTemplate);
                test(fixture);
            }
            finally
            {
                Application.Current.Resources.MergedDictionaries.Remove(theme);
                TemplateFlow.Params = previousTemplates;
                TestEnvironment.SetConfig(previousConfig);
            }
        });
    }

    private static object? ReadField(object owner, string name)
        => owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner);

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

    private sealed class WorkspaceFixture : IDisposable
    {
        public FlowEngineManager Manager { get; }
        public ViewFlow View => Manager.View;
        public STNodeEditor Editor => View.STNodeEditorMain;
        public FlowTemplateWorkspaceController Controller { get; }
        public TemplateModel<FlowParam> A { get; } = CreateTemplate(101, "A");
        public TemplateModel<FlowParam> B { get; } = CreateTemplate(202, "B");
        public TemplateModel<FlowParam> C { get; } = CreateTemplate(303, "C");
        public Func<bool> Confirm { get; set; } = () => false;
        public int ConfirmCalls { get; private set; }
        public object? DocumentBaseline => ReadField(View, "_documentLoadedContentHash");

        public WorkspaceFixture(bool associateInitialTemplate, Func<TemplateFlow>? createFlowTemplate)
        {
            foreach (var template in new[] { A, B, C }) TemplateFlow.Params.Add(template);
            Manager = new FlowEngineManager(createFlowTemplate);
            var session = (FlowExecutionSession)ReadField(View, "_executionSession")!;
            ((FlowTemplateWorkspaceController)ReadField(session, "_templateWorkspace")!).Dispose();
            Controller = new FlowTemplateWorkspaceController(Manager, View,
                () => Task.CompletedTask,
                () => { }, () => { }, _ => { }, _ => { },
                () => { ConfirmCalls++; return Confirm(); });
            typeof(FlowExecutionSession).GetField("_templateWorkspace", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session, Controller);
            View.FlowEngineControl.LoadFromBase64(A.Value.DataBase64);
            if (associateInitialTemplate)
            {
                Controller.AdoptSavedCanvas(A);
                View.SetDocumentBaseline(A.Value);
            }
        }

        public void MakeDirty()
        {
            Editor.ExecuteEditTransaction("Move draft node", () => Editor.Nodes[0].Left += 80);
            var extra = new STNodeHub();
            extra.Create();
            Editor.Nodes.Add(extra);
            Editor.Undo();
            Assert.True(Editor.IsModified);
            Assert.True(Editor.CanUndo);
            Assert.True(Editor.CanRedo);
        }

        public void Dispose()
        {
            View.Dispose();
            Manager.DisplayFlow.Dispose();
            Manager.FlowEngineControl.Dispose();
            DockViewManager.GetInstance().RemoveView(View);
            (ReadField(Manager.Copilot, "_copilotAgentExtensionRegistration") as IDisposable)?.Dispose();
        }

        private static TemplateModel<FlowParam> CreateTemplate(int id, string name)
        {
            using var editor = new STNodeEditor();
            var node = new STNodeHub { Title = name + " node" };
            node.Create();
            editor.Nodes.Add(node);
            return new TemplateModel<FlowParam>(name, new FlowParam { Id = id, Name = name, DataBase64 = Convert.ToBase64String(editor.GetCanvasData()) });
        }
    }
}
