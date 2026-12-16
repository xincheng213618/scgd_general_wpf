using ColorVision.Common.MVVM;
using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing;
using ColorVision.Engine.FlowProcessing.PostProcess;
using ColorVision.Engine.Templates;
using ColorVision.Engine.Templates.Flow;
using FlowEngineLib;
using FlowEngineLib.Base;
using Newtonsoft.Json;
using System.IO;
using System.Reflection;
using System.Windows;

namespace ColorVision.UI.Tests;

public sealed class PostProcessManagerPersistenceTests
{
    [Fact]
    public async Task ALoadedButUnregisteredPostProcessorIsKeptAsDataUntilItsModuleReturns()
    {
        await WpfTestHost.Invoke(async () =>
        {
            DirectoryInfo directory = Directory.CreateTempSubdirectory("ColorVision-PostProcessCatalog-");
            string path = Path.Combine(directory.FullName, "PostProcessConfig.json");
            string typeName = typeof(TrackingPostProcessor).FullName!;
            const string config = """{"Value":19,"Destination":"retain"}""";
            try
            {
                File.WriteAllText(path, JsonConvert.SerializeObject(new[]
                {
                    new PostProcessPersist
                    {
                        Name = "Report", TemplateName = "Flow", FlowKey = "flow:fixture", ProcessTypeFullName = typeName,
                        ConfigJson = config, Tag = "Keep", FailurePolicy = PostProcessFailurePolicy.Required
                    }
                }));
                // This test assembly is already loaded. It deliberately contributes nothing to the first host.
                var empty = new AssemblyHandler(registeredAssembliesOnly: true);
                empty.CreateHostCatalog(_ => { }).Seal();
                var unavailable = new PostProcessManager(path, empty);
                var original = Assert.Single(unavailable.ProcessMetas);
                Assert.Null(original.PostProcessor);
                Assert.Empty(unavailable.Processes);
                Assert.False(original.HasUnreadableConfiguration);
                var result = Assert.Single(await PostProcessExecutionRunner.ExecuteAsync(
                    unavailable.ProcessMetas, new PostProcessContext(new PostProcessConfig()) { FlowName = "Flow" }));
                Assert.Equal(PostProcessExecutionStatus.Unavailable, result.Status);
                Assert.Equal(PostProcessFailurePolicy.Required, result.FailurePolicy);

                unavailable.ProcessMetas.Add(new PostProcessMeta { Name = "Later", TemplateName = "Other" });
                var persisted = JsonConvert.DeserializeObject<PostProcessPersist[]>(File.ReadAllText(path))!;
                Assert.Equal(["Report", "Later"], persisted.Select(entry => entry.Name));
                Assert.Equal(typeName, persisted[0].ProcessTypeFullName);
                Assert.Equal("flow:fixture", persisted[0].FlowKey);
                Assert.Equal(config, persisted[0].ConfigJson);
                Assert.Equal("Keep", persisted[0].Tag);
                Assert.Equal(PostProcessFailurePolicy.Required, persisted[0].FailurePolicy);

                var restored = new AssemblyHandler(registeredAssembliesOnly: true);
                restored.CreateHostCatalog(catalog => catalog.AddPlugin("fixture", typeof(TrackingPostProcessor).Assembly)).Seal();
                var manager = new PostProcessManager(path, restored);
                var loaded = Assert.IsType<TrackingPostProcessor>(manager.ProcessMetas[0].PostProcessor);
                Assert.Equal(19, loaded.Config.Value);
                Assert.Equal("retain", loaded.Config.Destination);
                Assert.NotSame(loaded, Assert.Single(manager.Processes.OfType<TrackingPostProcessor>()));
            }
            finally
            {
                File.Delete(path);
                directory.Delete();
            }
        });
    }

    [Fact]
    public async Task RequiredPostProcessFollowsTheSavedTemplateAfterRename()
    {
        await WpfTestHost.Invoke(async () =>
        {
            DirectoryInfo directory = Directory.CreateTempSubdirectory("ColorVision-PostProcessRename-");
            string path = Path.Combine(directory.FullName, "PostProcessConfig.json");
            var template = new TemplateModel<FlowParam>("Inspection", new FlowParam { FlowKey = "flow:fixture-original" });
            var replacement = new TemplateModel<FlowParam>("INSPECTION", new FlowParam { FlowKey = "flow:fixture-replacement" });
            FieldInfo managerInstance = typeof(PostProcessManager).GetField("_instance", BindingFlags.Static | BindingFlags.NonPublic)!;
            object? previousManager = managerInstance.GetValue(null);
            try
            {
                File.WriteAllText(path, JsonConvert.SerializeObject(new[]
                {
                    new PostProcessPersist
                    {
                        Name = "Required archive", TemplateName = template.Key,
                        ProcessTypeFullName = "ColorVision.Tests.MissingArchive", FailurePolicy = PostProcessFailurePolicy.Required
                    }
                }));
                var manager = new PostProcessManager(path);
                managerInstance.SetValue(null, manager);
                FlowRunFinalizedData beforeRename = await Finalize(template);
                Assert.Equal(FlowFinalOutcome.Failed, beforeRename.FinalOutcome);

                TemplateFlow.Params.Add(template);
                TemplateFlow.Params.Add(replacement);
                Assert.Throws<InvalidOperationException>(() => PostProcessManager.BindLegacyTemplatesBeforeRename(template));
                Assert.Null(Assert.Single(manager.ProcessMetas).FlowKey);
                FlowRunFinalizedData ambiguous = await Finalize(template);
                Assert.Equal(FlowFinalOutcome.Failed, ambiguous.FinalOutcome);
                Assert.Equal(EngineLocalization.Get("流程名称重复，请编辑后处理项并重新选择绑定模板。"),
                    Assert.Single(ambiguous.PostProcessResults).Message);
                TemplateFlow.Params.Remove(replacement);

                using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    Exception? blocked = Record.Exception(() => PostProcessManager.BindLegacyTemplatesBeforeRename(template));
                    Assert.True(blocked is IOException or UnauthorizedAccessException, blocked?.ToString());
                    Assert.Null(Assert.Single(manager.ProcessMetas).FlowKey);
                    Assert.Null(ReadBinding().FlowKey);
                }
                PostProcessManager.BindLegacyTemplatesBeforeRename(template);
                Assert.Equal(template.Value.FlowKey, ReadBinding().FlowKey);

                template.Key = "Renamed inspection";
                TemplateFlow.Params.Add(replacement);
                managerInstance.SetValue(null, new PostProcessManager(path));
                FlowRunFinalizedData afterRename = await Finalize(template);
                Assert.Equal(FlowFinalOutcome.Failed, afterRename.FinalOutcome);
                Assert.Equal("Required archive", Assert.Single(afterRename.PostProcessResults).Name);

                TemplateFlow.Params.Remove(template);
                FlowRunFinalizedData otherTemplate = await Finalize(replacement);
                Assert.Equal(FlowFinalOutcome.Succeeded, otherTemplate.FinalOutcome);
                Assert.Empty(otherTemplate.PostProcessResults);
            }
            finally
            {
                managerInstance.SetValue(null, previousManager);
                TemplateFlow.Params.Remove(template);
                TemplateFlow.Params.Remove(replacement);
                File.Delete(path);
                directory.Delete();
            }

            PostProcessPersist ReadBinding() => Assert.Single(JsonConvert.DeserializeObject<PostProcessPersist[]>(File.ReadAllText(path))!);
        });

        static Task<FlowRunFinalizedData> Finalize(TemplateModel<FlowParam> flow)
            => new FlowRunFinalizer(new DefaultFlowPostProcessExecutor(), new NoPersistence()).FinalizeAsync(new FlowRunFinalizationRequest(
                new FlowRunResult("start", "SN-1", FlowStatus.Completed, 0, string.Empty), new MeasureBatchModel(), flow.Key, 0) { FlowKey = flow.Value.FlowKey },
                journalScope: null);
    }

    private sealed class NoPersistence : IFlowRunFinalizationPersistence
    {
        public void ApplyRequiredPostProcessFailure(MeasureBatchModel batch, IReadOnlyList<PostProcessExecutionResult> results) { }
        public void RecordFallbackRun(FlowRunFinalizationRequest request, FlowStatus status) { }
    }

    [Fact]
    public async Task FinalizerAwaitsRequiredPostProcessBeforeRunningLaterSteps()
    {
        const string flowKey = "flow:async-post-process";
        DirectoryInfo directory = Directory.CreateTempSubdirectory("ColorVision-AsyncPostProcess-");
        string path = Path.Combine(directory.FullName, "PostProcessConfig.json");
        FieldInfo managerInstance = typeof(PostProcessManager).GetField("_instance", BindingFlags.Static | BindingFlags.NonPublic)!;
        object? previousManager = managerInstance.GetValue(null);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var terminal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int laterExecutions = 0;
        try
        {
            WpfTestHost.Invoke(() =>
            {
                var manager = new PostProcessManager(path);
                manager.ProcessMetas.Add(new PostProcessMeta
                {
                    Name = "Close", FlowKey = flowKey, FailurePolicy = PostProcessFailurePolicy.Required,
                    PostProcessor = new PendingPostProcessor(started, terminal.Task)
                });
                manager.ProcessMetas.Add(new PostProcessMeta
                {
                    Name = "Later report", FlowKey = flowKey,
                    PostProcessor = new CallbackPostProcessor(() =>
                    {
                        Application.Current.Dispatcher.VerifyAccess();
                        laterExecutions++;
                    })
                });
                managerInstance.SetValue(null, manager);
            });

            var finalizer = new FlowRunFinalizer(new DefaultFlowPostProcessExecutor(), new NoPersistence());
            Task<FlowRunFinalizedData> finalization = finalizer.FinalizeAsync(new FlowRunFinalizationRequest(
                new FlowRunResult("start", "SN-1", FlowStatus.Completed, 0, string.Empty), new MeasureBatchModel(), "Inspection", 0) { FlowKey = flowKey },
                journalScope: null);
            Assert.Same(started.Task, await Task.WhenAny(started.Task, finalization).WaitAsync(TimeSpan.FromSeconds(5)));
            WpfTestHost.Invoke(() =>
            {
                Assert.False(finalization.IsCompleted);
                Assert.Equal(0, laterExecutions);
                PostProcessManager.GetInstance().ProcessMetas[0].FailurePolicy = PostProcessFailurePolicy.Warning;
                terminal.SetException(new InvalidOperationException("close failed"));
            });

            FlowRunFinalizedData result = await finalization.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(FlowFinalOutcome.Failed, result.FinalOutcome);
            Assert.Collection(result.PostProcessResults,
                failure =>
                {
                    Assert.Equal(PostProcessFailurePolicy.Required, failure.FailurePolicy);
                    Assert.Equal(PostProcessExecutionStatus.ThrewException, failure.Status);
                    Assert.Equal("close failed", failure.Message);
                },
                later => Assert.True(later.Succeeded));
            Assert.Equal(1, laterExecutions);
        }
        finally
        {
            terminal.TrySetResult(false);
            WpfTestHost.Invoke(() => managerInstance.SetValue(null, previousManager));
            File.Delete(path);
            directory.Delete();
        }
    }

    private sealed class PendingPostProcessor(TaskCompletionSource started, Task<bool> terminal) : IPostProcessor
    {
        public bool Process(PostProcessContext ctx) => throw new InvalidOperationException("Called the synchronous entry point.");

        public ValueTask<bool> ProcessAsync(PostProcessContext ctx)
        {
            Application.Current.Dispatcher.VerifyAccess();
            started.SetResult();
            return new ValueTask<bool>(terminal);
        }
    }

    private sealed class CallbackPostProcessor(Action callback) : IPostProcessor
    {
        public bool Process(PostProcessContext ctx)
        {
            callback();
            return true;
        }
    }

    [Theory]
    [InlineData(PostProcessFailurePolicy.Required, FlowFinalOutcome.Failed)]
    [InlineData(PostProcessFailurePolicy.Warning, FlowFinalOutcome.SucceededWithWarnings)]
    public async Task UnreadableConfigurationPreservesOrderAndItsFailurePolicy(
        PostProcessFailurePolicy policy, FlowFinalOutcome expectedOutcome)
    {
        await WpfTestHost.Invoke(async () =>
        {
            DirectoryInfo directory = Directory.CreateTempSubdirectory("ColorVision-PostProcess-");
            string path = Path.Combine(directory.FullName, "PostProcessConfig.json");
            string processorType = typeof(TrackingPostProcessor).FullName!;
            const string missingType = "ColorVision.Tests.MissingPostProcessor";
            const string invalidJson = """{"Value":7,"Destination":{}}""";
            try
            {
                File.WriteAllText(path, JsonConvert.SerializeObject(new[]
                {
                    new PostProcessPersist
                    {
                        Name = "Unreadable archive", TemplateName = "Flow", ProcessTypeFullName = processorType,
                        ConfigJson = invalidJson, Tag = "Preserve", FailurePolicy = policy
                    },
                    new PostProcessPersist
                    {
                        Name = "Unavailable module", TemplateName = "Other flow", ProcessTypeFullName = missingType,
                        ConfigJson = "{}", FailurePolicy = PostProcessFailurePolicy.Warning
                    },
                    new PostProcessPersist
                    {
                        Name = "Later report", TemplateName = "Flow", ProcessTypeFullName = processorType,
                        ConfigJson = """{"Value":9}""", FailurePolicy = PostProcessFailurePolicy.Required
                    }
                }));

                var manager = new PostProcessManager(path);
                Assert.Equal(new[] { "Unreadable archive", "Unavailable module", "Later report" },
                    manager.ProcessMetas.Select(meta => meta.Name));
                Assert.Null(manager.ProcessMetas[0].PostProcessor);
                Assert.True(manager.ProcessMetas[0].HasUnreadableConfiguration);
                Assert.Null(manager.ProcessMetas[1].PostProcessor);
                Assert.False(manager.ProcessMetas[1].HasUnreadableConfiguration);
                var later = Assert.IsType<TrackingPostProcessor>(manager.ProcessMetas[2].PostProcessor);
                Assert.Equal(9, later.Config.Value);

                var results = await PostProcessExecutionRunner.ExecuteAsync(
                    manager.ProcessMetas.Where(meta => meta.TemplateName == "Flow"),
                    new PostProcessContext(new PostProcessConfig()) { FlowName = "Flow" });
                Assert.Collection(results,
                    unavailable =>
                    {
                        Assert.Equal("Unreadable archive", unavailable.Name);
                        Assert.Equal(PostProcessExecutionStatus.Unavailable, unavailable.Status);
                        Assert.Equal(processorType, unavailable.ProcessTypeName);
                        Assert.Equal(policy, unavailable.FailurePolicy);
                    },
                    succeeded =>
                    {
                        Assert.Equal("Later report", succeeded.Name);
                        Assert.True(succeeded.Succeeded);
                    });
                Assert.Equal(1, later.Executions);
                Assert.Equal(expectedOutcome, FlowFinalOutcomeResolver.Resolve(
                    new FlowRunResult("start", "SN-1", FlowStatus.Completed, 0, string.Empty), results));

                manager.ProcessMetas.Add(new PostProcessMeta { Name = "New step", TemplateName = "Flow" });
                List<PostProcessPersist> saved = JsonConvert.DeserializeObject<List<PostProcessPersist>>(File.ReadAllText(path))!;
                Assert.Equal(4, saved.Count);
                Assert.Equal(processorType, saved[0].ProcessTypeFullName);
                Assert.Equal(invalidJson, saved[0].ConfigJson);
                Assert.Equal("Preserve", saved[0].Tag);
                Assert.Equal(policy, saved[0].FailurePolicy);
                Assert.Equal(missingType, saved[1].ProcessTypeFullName);

                var prototype = Assert.IsType<TrackingPostProcessor>(Assert.Single(manager.Processes,
                    process => process.GetType().FullName == manager.ProcessMetas[0].ProcessTypeFullName));
                var edit = new PostProcessMetaEditViewModel(
                    [new TemplateModel<FlowParam>("Flow", new FlowParam())], manager.Processes,
                    saved[0].Name, saved[0].TemplateName, prototype, saved[0].Tag, saved[0].FailurePolicy, "Edit");
                var draft = Assert.IsType<TrackingPostProcessor>(edit.SelectedProcess);
                Assert.NotSame(prototype, draft);
                draft.Config.Value = 17;
                Assert.Equal(0, prototype.Config.Value);

                saved[0].ConfigJson = JsonConvert.SerializeObject(draft.Config);
                File.WriteAllText(path, JsonConvert.SerializeObject(saved));
                var recovered = new PostProcessManager(path);
                Assert.False(recovered.ProcessMetas[0].HasUnreadableConfiguration);
                Assert.Equal(17, Assert.IsType<TrackingPostProcessor>(recovered.ProcessMetas[0].PostProcessor).Config.Value);
            }
            finally
            {
                File.Delete(path);
                directory.Delete();
            }
        });
    }

    [Fact]
    public void AConfigurableSharedInstanceCannotBeMutatedByLoadOrRepair()
    {
        WpfTestHost.Invoke(() =>
        {
            DirectoryInfo directory = Directory.CreateTempSubdirectory("ColorVision-PostProcessShared-");
            string path = Path.Combine(directory.FullName, "PostProcessConfig.json");
            try
            {
                File.WriteAllText(path, JsonConvert.SerializeObject(new[]
                {
                    new PostProcessPersist
                    {
                        Name = "Shared action", TemplateName = "Flow",
                        ProcessTypeFullName = typeof(SharedPostProcessor).FullName!, ConfigJson = """{"Value":99}"""
                    }
                }));
                var manager = new PostProcessManager(path);
                Assert.Null(Assert.Single(manager.ProcessMetas).PostProcessor);
                var prototype = Assert.Single(manager.Processes.OfType<SharedPostProcessor>());

                var edit = new PostProcessMetaEditViewModel(
                    [new TemplateModel<FlowParam>("Flow", new FlowParam())], manager.Processes,
                    "Shared action", "Flow", prototype, string.Empty, PostProcessFailurePolicy.Warning, "Edit");

                Assert.Null(edit.SelectedProcess);
                Assert.Equal(0, prototype.Config.Value);
            }
            finally
            {
                File.Delete(path);
                directory.Delete();
            }
        });
    }

    public sealed class TrackingPostProcessor : IPostProcessor
    {
        public TrackingConfig Config { get; } = new();
        public int Executions { get; private set; }

        public object GetConfig() => Config;

        public void SetConfig(string configJson) => JsonConvert.PopulateObject(configJson, Config);

        public bool Process(PostProcessContext ctx)
        {
            Executions++;
            return true;
        }
    }

    public sealed class TrackingConfig : ViewModelBase
    {
        public int Value { get; set; }
        public string? Destination { get; set; }
    }

    public sealed class SharedPostProcessor : IPostProcessor
    {
        public TrackingConfig Config { get; } = new();

        public object GetConfig() => Config;
        public void SetConfig(string configJson) => JsonConvert.PopulateObject(configJson, Config);
        public IPostProcessor CreateInstance() => this;
        public bool Process(PostProcessContext ctx) => true;
    }
}
