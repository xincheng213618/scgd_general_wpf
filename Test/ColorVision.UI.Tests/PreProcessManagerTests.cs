using ColorVision.Engine;
using ColorVision.Engine.FlowProcessing.Editor;
using ColorVision.Engine.FlowProcessing.PostProcess;
using ColorVision.Engine.FlowProcessing.PreProcess;
using ColorVision.UI;
using log4net;
using log4net.Appender;
using log4net.Core;
using log4net.Repository.Hierarchy;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.UI.Tests;

public sealed class PreProcessManagerTests
{
    [Fact]
    public void FreshConfigurationPersistsOneEnabledCacheCleanup()
    {
        WpfTestHost.Invoke(() =>
        {
            using var config = new IsolatedConfig();
            var manager = config.Load();
            var action = Assert.Single(manager.Processes);
            var cleanup = Assert.IsType<FolderSizePreProcessor>(action.Process);

            Assert.True(action.IsEnabled);
            Assert.Same(action, manager.SelectedProcess);
            Assert.Equal(100L * 1024 * 1024 * 1024, cleanup.Config.TriggerSizeBytes);
            Assert.Equal(50L * 1024 * 1024 * 1024, cleanup.Config.TargetSizeBytes);

            var restored = config.Load();
            Assert.True(Assert.Single(restored.Processes).IsEnabled);
            Assert.IsType<FolderSizePreProcessor>(Assert.Single(restored.GetEnabledProcesses("Any flow")));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SavedDisabledOrRemovedCleanupIsNotReenabled(bool remove)
    {
        WpfTestHost.Invoke(() =>
        {
            using var config = new IsolatedConfig();
            var manager = config.Load();
            var action = Assert.Single(manager.Processes);
            if (remove)
            {
                manager.Processes.Remove(action);
            }
            else
            {
                var cleanup = Assert.IsType<FolderSizePreProcessor>(action.Process);
                cleanup.Config.FolderPaths = [@"C:\custom-cache"];
                cleanup.Config.TriggerSizeBytes = 20L * 1024 * 1024 * 1024;
                action.IsEnabled = false;
            }

            var restored = config.Load();
            Assert.Empty(restored.GetEnabledProcesses("Any flow"));
            if (remove)
            {
                Assert.Empty(restored.Processes);
            }
            else
            {
                var cleanup = Assert.IsType<FolderSizePreProcessor>(Assert.Single(restored.Processes).Process);
                Assert.Equal([@"C:\custom-cache"], cleanup.Config.FolderPaths);
                Assert.Equal(20L * 1024 * 1024 * 1024, cleanup.Config.TriggerSizeBytes);
            }
        });
    }

    [Fact]
    public void LegacyTemplateRestrictionsAreIgnoredWhileEnabledOrderIsPreserved()
    {
        WpfTestHost.Invoke(() =>
        {
            using var config = new IsolatedConfig();
            Directory.CreateDirectory(Path.GetDirectoryName(config.Path)!);
            File.WriteAllText(config.Path, JsonConvert.SerializeObject(new[]
            {
                new { ProcessTypeFullName = typeof(ScriptPreProcessor).FullName, ConfigJson = "{}", ActionName = "First", IsEnabled = true, TemplateNames = "Old flow" },
                new { ProcessTypeFullName = typeof(FolderSizePreProcessor).FullName, ConfigJson = "{}", ActionName = "Disabled", IsEnabled = false, TemplateNames = "" },
                new { ProcessTypeFullName = typeof(FolderSizePreProcessor).FullName, ConfigJson = "{}", ActionName = "Last", IsEnabled = true, TemplateNames = "Other flow" }
            }));

            var manager = config.Load();
            var enabled = manager.GetEnabledProcesses("Unrelated flow");
            Assert.Equal(2, enabled.Count);
            Assert.Same(manager.Processes[0].Process, enabled[0]);
            Assert.Same(manager.Processes[2].Process, enabled[1]);

            manager.SavePersisted();
            var saved = JArray.Parse(File.ReadAllText(config.Path));
            Assert.All(saved.Cast<JObject>(), item => Assert.Null(item.Property("TemplateNames")));
            Assert.Equal(2, config.Load().GetEnabledProcesses("Another flow").Count);
        });
    }

    [Theory]
    [InlineData(0, 0, true)]
    [InlineData(17, 23, true)]
    [InlineData(17, 23, false)]
    public async Task ConfiguredScriptDrainsBothPipesAndKeepsItsExitPolicy(int maxChars, int exitCode, bool stopOnFailure)
    {
        using var config = new IsolatedConfig();
        string directory = Path.GetDirectoryName(config.Path)!;
        Directory.CreateDirectory(directory);
        string scriptFile = Path.Combine(directory, "output.cmd");
        var logger = (Logger)LogManager.GetLogger(typeof(ScriptPreProcessor).Assembly, typeof(ScriptPreProcessor)).Logger;
        var hierarchy = Assert.IsType<Hierarchy>(logger.Repository);
        bool wasConfigured = hierarchy.Configured;
        Level previousLevel = logger.Level;
        var appender = new MemoryAppender();
        try
        {
            File.WriteAllText(scriptFile, $$"""
                @echo off
                for /L %%i in (1,1,2048) do (
                    echo stdout-0123456789012345678901234567890123456789012345678901234567890123456789
                    >&2 echo stderr-0123456789012345678901234567890123456789012345678901234567890123456789
                )
                exit /b {{exitCode}}
                """);
            File.WriteAllText(config.Path, JsonConvert.SerializeObject(new[]
            {
                new
                {
                    ProcessTypeFullName = typeof(ScriptPreProcessor).FullName,
                    ConfigJson = JsonConvert.SerializeObject(new ScriptPreProcessorConfig
                    {
                        ScriptType = PreProcessScriptType.Cmd,
                        ScriptFile = scriptFile,
                        MaxOutputChars = maxChars,
                        TimeoutMs = 10_000,
                        StopFlowOnFailure = stopOnFailure,
                    }),
                    ActionName = "Capture script output",
                    IsEnabled = true,
                },
            }));
            var manager = WpfTestHost.Invoke(() => config.Load());
            Assert.IsType<ScriptPreProcessor>(Assert.Single(manager.GetEnabledProcesses("Flow")));
            hierarchy.Configured = true;
            logger.Level = Level.Info;
            logger.AddAppender(appender);

            string? failure = await WpfTestHost.Invoke(() => manager.ExecuteWithFailureReasonAsync("Flow", "SN", null))
                .WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(exitCode != 0 && stopOnFailure, failure != null);
            if (failure != null)
                Assert.Contains("Capture script output", failure);

            string[] messages = appender.GetEvents().Select(entry => entry.RenderedMessage ?? string.Empty).ToArray();
            string[] expected = maxChars == 0 ? [] : ["ScriptPreProcessor stdout: stdout-0123456789", "ScriptPreProcessor stderr: stderr-0123456789"];
            Assert.Equal(expected, messages.Where(message => message.StartsWith("ScriptPreProcessor std", StringComparison.Ordinal)));
            string outcome = exitCode == 0
                ? "ExitCode=0"
                : string.Format(ColorVision.Engine.Properties.Resources.CommandLineScript_ExecutionFailedWithDetail, exitCode, "stderr-0123456789");
            Assert.Contains(messages, message => message.Contains(outcome, StringComparison.Ordinal));
        }
        finally
        {
            logger.RemoveAppender(appender);
            appender.Close();
            logger.Level = previousLevel;
            hierarchy.Configured = wasConfigured;
            File.Delete(scriptFile);
        }
    }

    [Fact]
    public async Task EnabledUnreadableActionBlocksEveryPreprocessorAndPreservesItsRawConfiguration()
    {
        using var config = new IsolatedConfig();
        const string brokenJson = """{"Marker":7,"Broken":@}""";
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(config.Path)!);
        File.WriteAllText(config.Path, JsonConvert.SerializeObject(new[]
        {
            new { ProcessTypeFullName = typeof(CountingPreProcessor).FullName, ConfigJson = "{}", ActionName = "Healthy first", IsEnabled = true },
            new { ProcessTypeFullName = typeof(PartiallyConfiguredPreProcessor).FullName, ConfigJson = brokenJson, ActionName = "Unreadable action", IsEnabled = true }
        }));

        var manager = WpfTestHost.Invoke(() =>
        {
            AssemblyHandler.GetInstance().RegisterAssembly(typeof(PartiallyConfiguredPreProcessor).Assembly);
            return config.Load();
        });
        var healthy = Assert.IsType<CountingPreProcessor>(manager.Processes[0].Process);
        var partial = Assert.IsType<PartiallyConfiguredPreProcessor>(manager.Processes[1].Process);
        Assert.Equal(7, partial.Marker);

        Assert.False(await WpfTestHost.Invoke(() => manager.ExecuteAsync("Flow", "SN")));
        Assert.Equal(0, healthy.Executions);
        Assert.Equal(0, partial.Executions);

        WpfTestHost.Invoke(() =>
        {
            manager.Processes[1].ActionName = "Renamed unreadable action";
            var saved = JArray.Parse(File.ReadAllText(config.Path));
            Assert.Equal(brokenJson, saved[1]!["ConfigJson"]!.Value<string>());
            Assert.True(saved[1]!["IsEnabled"]!.Value<bool>());

            manager.Processes[1].IsEnabled = false;
            Assert.Same(healthy, Assert.Single(manager.GetEnabledProcesses("Flow")));
        });
        Assert.True(await WpfTestHost.Invoke(() => manager.ExecuteAsync("Flow", "SN")));
        Assert.Equal(1, healthy.Executions);
        Assert.Equal(0, partial.Executions);

        var restored = WpfTestHost.Invoke(() => config.Load());
        Assert.False(restored.Processes[1].IsEnabled);
        Assert.Equal(brokenJson, JArray.Parse(File.ReadAllText(config.Path))[1]!["ConfigJson"]!.Value<string>());
    }

    [Fact]
    public void MalformedCacheCleanupConfigurationDoesNotExposeTheDefaultProcessorForExecution()
    {
        WpfTestHost.Invoke(() =>
        {
            using var config = new IsolatedConfig();
            const string brokenJson = """{"FolderPaths":"not-an-array"}""";
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(config.Path)!);
            File.WriteAllText(config.Path, JsonConvert.SerializeObject(new[]
            {
                new { ProcessTypeFullName = typeof(FolderSizePreProcessor).FullName, ConfigJson = brokenJson, ActionName = "Configured cleanup", IsEnabled = true }
            }));

            var manager = config.Load();
            Assert.True(Assert.Single(manager.Processes).IsEnabled);
            var failure = Assert.Throws<InvalidOperationException>(() => manager.GetEnabledProcesses("Flow"));
            Assert.Contains("Configured cleanup", failure.Message);
            manager.SavePersisted();
            Assert.Equal(brokenJson, JArray.Parse(File.ReadAllText(config.Path))[0]!["ConfigJson"]!.Value<string>());
        });
    }

    [Theory]
    [InlineData("[{")]
    [InlineData("null")]
    [InlineData(" ")]
    [InlineData("[null]")]
    [InlineData("[{}]")]
    public async Task UnreadableExistingConfigurationStopsTheFlow(string content)
    {
        using var config = new IsolatedConfig();
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(config.Path)!);
        File.WriteAllText(config.Path, content);
        var manager = WpfTestHost.Invoke(() => config.Load());

        Assert.False(await WpfTestHost.Invoke(() => manager.ExecuteAsync("Flow", "SN")));
        Assert.Equal(EngineLocalization.Get("Flow_PreProcess_ConfigUnavailable"),
            await WpfTestHost.Invoke(() => manager.ExecuteWithFailureReasonAsync("Flow", "SN", null)));
        Assert.Empty(manager.Processes);
    }

    [Fact]
    public async Task ValidEmptyConfigurationStillAllowsExecutionWithoutCreatingDefaults()
    {
        using var config = new IsolatedConfig();
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(config.Path)!);
        File.WriteAllText(config.Path, "[]");
        var manager = WpfTestHost.Invoke(() => config.Load());

        Assert.Empty(manager.Processes);
        Assert.True(await WpfTestHost.Invoke(() => manager.ExecuteAsync("Flow", "SN")));
        Assert.Equal("[]", File.ReadAllText(config.Path));
    }

    [Fact]
    public void SavingUnreadableConfigurationPreservesEveryOriginalByte()
    {
        WpfTestHost.Invoke(() =>
        {
            using var config = new IsolatedConfig();
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(config.Path)!);
            byte[] broken = [.. new UTF8Encoding(encoderShouldEmitUTF8Identifier: true).GetPreamble(), .. "[\r\n{"u8];
            File.WriteAllBytes(config.Path, broken);
            var manager = config.Load();

            manager.SavePersisted();

            Assert.Equal(broken, File.ReadAllBytes(config.Path));
        });
    }

    [Fact]
    public void ReloadButtonRecoversOnlyAfterAReadableConfigurationIsRestored()
    {
        WpfTestHost.Invoke(() =>
        {
            using var config = new IsolatedConfig();
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(config.Path)!);
            File.WriteAllText(config.Path, "[");
            var manager = config.Load();
            var theme = new ResourceDictionary { Source = new Uri("/ColorVision.Themes;component/Themes/Theme.xaml", UriKind.Relative) };
            Application.Current.Resources.MergedDictionaries.Add(theme);
            FlowProcessingManagerWindow? window = null;
            try
            {
                var postManager = new PostProcessManager(config.Path + ".post");
                window = new FlowProcessingManagerWindow(manager, postManager) { ShowActivated = false, Left = -10000, Top = -10000 };
                window.Show();
                var tabs = Assert.IsType<TabControl>(window.FindName("ProcessTabs"));
                Assert.Equal(2, tabs.Items.Count);
                var preTab = Assert.IsType<TabItem>(tabs.Items[0]);
                var postTab = Assert.IsType<TabItem>(tabs.Items[1]);
                Assert.Same(preTab, tabs.SelectedItem);
                var preView = Assert.IsType<PreProcessManagerView>(preTab.Content);
                Assert.Same(manager, preView.DataContext);
                var reload = Assert.IsType<Button>(window.FindName("ReloadConfigButton"));
                Assert.Equal(Visibility.Visible, reload.Visibility);
                Assert.False(manager.SaveCommand.CanExecute(null));

                File.Delete(config.Path);
                reload.Command.Execute(reload.CommandParameter);
                Assert.True(manager.HasConfigurationLoadFailure);
                Assert.False(File.Exists(config.Path));

                File.WriteAllText(config.Path, JsonConvert.SerializeObject(new[]
                {
                    new { ProcessTypeFullName = typeof(FolderSizePreProcessor).FullName, ConfigJson = "{}", ActionName = "Restored cleanup", IsEnabled = false }
                }));
                using (new FileStream(config.Path, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    reload.Command.Execute(reload.CommandParameter);
                    Assert.True(manager.HasConfigurationLoadFailure);
                    Assert.Empty(manager.Processes);
                }

                reload.Command.Execute(reload.CommandParameter);
                Assert.False(manager.HasConfigurationLoadFailure);
                Assert.Equal(Visibility.Collapsed, reload.Visibility);
                Assert.True(manager.SaveCommand.CanExecute(null));
                PreProcessAction restored = Assert.Single(manager.Processes);
                Assert.Equal("Restored cleanup", restored.ActionName);
                Assert.False(restored.IsEnabled);

                manager.SelectedProcess = restored;
                tabs.SelectedItem = postTab;
                var postView = Assert.IsType<PostProcessManagerView>(postTab.Content);
                Assert.Same(postManager, postView.DataContext);
                tabs.SelectedItem = preTab;
                Assert.Same(preView, preTab.Content);
                Assert.Same(restored, manager.SelectedProcess);
            }
            finally
            {
                window?.Close();
                Application.Current.Resources.MergedDictionaries.Remove(theme);
            }
        });
    }

    [Fact]
    public void FailedAtomicReplacementPreservesThePreviousConfigurationAndCanBeRetried()
    {
        WpfTestHost.Invoke(() =>
        {
            using var config = new IsolatedConfig();
            string directory = System.IO.Path.GetDirectoryName(config.Path)!;
            Directory.CreateDirectory(directory);
            byte[] previous = "[]"u8.ToArray();
            File.WriteAllBytes(config.Path, previous);
            var manager = config.Load();
            var option = Assert.Single(manager.AvailableProcessTypes, item => item.ProcessType == typeof(FolderSizePreProcessor));

            using (File.OpenRead(config.Path))
            {
                manager.AddProcessCommand.Execute(option);
                Assert.Equal(previous, File.ReadAllBytes(config.Path));
                Assert.Equal(config.Path, Assert.Single(Directory.EnumerateFiles(directory)));
            }

            manager.SavePersisted();
            Assert.Single(JArray.Parse(File.ReadAllText(config.Path)));
            Assert.Equal(config.Path, Assert.Single(Directory.EnumerateFiles(directory)));
        });
    }

    [Fact]
    public void SerializationFailureCannotPublishOnlyPartOfTheConfiguration()
    {
        WpfTestHost.Invoke(() =>
        {
            using var config = new IsolatedConfig();
            AssemblyHandler.GetInstance().RegisterAssembly(typeof(CountingPreProcessor).Assembly);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(config.Path)!);
            byte[] previous = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new[]
            {
                new { ProcessTypeFullName = typeof(CountingPreProcessor).FullName, ConfigJson = "{}", ActionName = "First", IsEnabled = true },
                new { ProcessTypeFullName = typeof(CountingPreProcessor).FullName, ConfigJson = "{}", ActionName = "Second", IsEnabled = true }
            }));
            File.WriteAllBytes(config.Path, previous);
            var manager = config.Load();
            Assert.IsType<CountingPreProcessor>(manager.Processes[1].Process).FailConfigRead = true;

            manager.SavePersisted();

            Assert.Equal(previous, File.ReadAllBytes(config.Path));
        });
    }

    [PreProcess("Counting test action")]
    public class CountingPreProcessor : IPreProcessor
    {
        public int Executions { get; private set; }
        public bool FailConfigRead { get; set; }

        public virtual object? GetConfig() => FailConfigRead ? throw new InvalidOperationException("Cannot read test configuration.") : null;

        public Task<bool> PreProcess(PreProcessContext ctx)
        {
            Executions++;
            return Task.FromResult(true);
        }
    }

    [PreProcess("Partially configured test action")]
    public sealed class PartiallyConfiguredPreProcessor : CountingPreProcessor, IPreProcessor
    {
        public int Marker { get; private set; }

        public override object GetConfig() => new { Marker };

        public void SetConfig(string configJson)
        {
            using var reader = new JsonTextReader(new StringReader(configJson));
            while (reader.Read())
            {
                if (reader.TokenType == JsonToken.PropertyName && Equals(reader.Value, nameof(Marker)))
                    Marker = reader.ReadAsInt32() ?? 0;
            }
        }
    }

    private sealed class IsolatedConfig : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"ColorVision_PreProcess_{Guid.NewGuid():N}", "PreProcessConfig.json");

        public PreProcessManager Load()
        {
            AssemblyHandler.GetInstance().RegisterAssembly(typeof(PreProcessManager).Assembly);
            return new PreProcessManager(Path);
        }

        public void Dispose()
        {
            if (File.Exists(Path)) File.Delete(Path);
            string directory = System.IO.Path.GetDirectoryName(Path)!;
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }
}
