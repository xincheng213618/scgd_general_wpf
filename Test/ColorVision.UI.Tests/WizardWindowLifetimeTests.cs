using ColorVision.UI.Desktop.Wizards;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

[Collection(AssemblyDiscoveryCollection.CollectionName)]
public sealed class WizardWindowLifetimeTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASecondWizardCannotClearTheFirstWindowOrReplaceItsInitializers(bool runInitializers)
    {
        await WpfTestHost.Invoke(async () =>
        {
            using var styles = new WizardStyles();
            var manager = Manager(typeof(Later<int>), typeof(ProbeStep<int>), typeof(Initializer<int>));
            var first = Open(manager, runInitializers: runInitializers);
            var firstSteps = manager.IWizardSteps;
            var step = Assert.IsType<ProbeStep<int>>(firstSteps[0]);
            var firstInitializer = Assert.IsType<Initializer<int>>(Assert.Single(manager.WizardInitializers));
            var other = Open(manager);
            var otherSteps = manager.IWizardSteps;
            var otherInitializer = Assert.IsType<Initializer<int>>(Assert.Single(manager.WizardInitializers));
            try
            {
                await Idle();
                Assert.NotSame(firstSteps, otherSteps);
                Assert.Equal(2, firstSteps.Count);
                Assert.Same(firstSteps, first.ListWizard.ItemsSource);
                Assert.True(step.HasWindowSubscriber);
                Assert.Equal(1, step.Refreshes);
                Click(first.BtnNext);
                await Idle();
                Assert.Equal(runInitializers ? 1 : 0, firstInitializer.Executions);
                Assert.Equal(0, otherInitializer.Executions);
                Assert.False(step.HasWindowSubscriber);
                Assert.Same(firstSteps[1], first.BorderContent.DataContext);
                Assert.Same(otherSteps[0], other.BorderContent.DataContext);
                first.Close();
                Assert.Same(otherSteps, manager.IWizardSteps);
            }
            finally { first.Close(); other.Close(); }
            Assert.Empty(manager.IWizardSteps);
            Assert.Empty(manager.WizardInitializers);
            Assert.False(Assert.IsType<ProbeStep<int>>(otherSteps[0]).HasWindowSubscriber);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClosingDuringApplyPreventsNavigationCompletionAndRestart(bool finish)
    {
        await WpfTestHost.Invoke(async () =>
        {
            using var styles = new WizardStyles();
            var manager = finish
                ? Manager(typeof(ProbeStep<int>), typeof(Initializer<int>))
                : Manager(typeof(ProbeStep<int>), typeof(Later<int>), typeof(Initializer<int>));
            var config = new WizardWindowConfig();
            int saves = 0;
            var window = Open(manager, config, () => { saves++; throw new IOException("Should not save."); });
            await Idle();
            var initializer = Assert.IsType<Initializer<int>>(Assert.Single(manager.WizardInitializers));
            var step = Assert.IsType<ProbeStep<int>>(manager.IWizardSteps[0]);
            step.Applying = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                var button = finish ? window.BtnFinish : window.BtnNext;
                Assert.True(button.IsEnabled);
                Click(button);
                Click(button);
                Assert.False(button.IsEnabled);
                Assert.Equal(1, step.Applies);
            }
            finally
            {
                window.Close();
                step.Applying.SetResult(true);
                await Idle();
            }
            Assert.Equal(0, initializer.Executions);
            Assert.False(step.HasWindowSubscriber);
            Assert.False(config.WizardCompletionKey);
            Assert.Equal(0, saves);
            Assert.Null(window.BorderContent.DataContext);
        });
    }

    [Fact]
    public async Task RequiredStepThatBecomesIncompleteDuringApplyIsRecheckedBeforeSaving()
    {
        await WpfTestHost.Invoke(async () =>
        {
            using var styles = new WizardStyles();
            var manager = Manager(typeof(ProbeStep<int>), typeof(Initializer<int>));
            int saves = 0;
            var window = Open(manager, save: () => { saves++; throw new IOException("Should not save."); });
            try
            {
                await Idle();
                var step = Assert.IsType<ProbeStep<int>>(Assert.Single(manager.IWizardSteps));
                var initializer = Assert.IsType<Initializer<int>>(Assert.Single(manager.WizardInitializers));
                step.IsRequired = true;
                var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                step.Applying = pending;
                Click(window.BtnFinish);
                Assert.Equal(1, step.Applies);
                step.ConfigurationStatus = false;
                pending.SetResult(true);
                await Idle();
                Assert.Equal(0, saves);
                Assert.Equal(0, initializer.Executions);
                Assert.Equal(2, step.Refreshes);
                Assert.Equal(Visibility.Visible, window.RequiredStepHint.Visibility);
                Assert.False(window.BtnFinish.IsEnabled);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public async Task CompletedMaintenanceDialogSavesOnceAndClosesWithoutRunningStartupInitializers()
    {
        await WpfTestHost.Invoke(async () =>
        {
            using var styles = new WizardStyles();
            var manager = Manager(typeof(ProbeStep<int>), typeof(Initializer<int>));
            var config = new WizardWindowConfig();
            int saves = 0;
            var originalMain = Application.Current.MainWindow;
            var host = new Window { ShowInTaskbar = false, ShowActivated = false, Opacity = 0 };
            try
            {
                Application.Current.MainWindow = host;
                host.Show();
                var window = Open(manager, config, () => saves++, runInitializers: false);
                window.Owner = host;
                var initializer = Assert.IsType<Initializer<int>>(Assert.Single(manager.WizardInitializers));
                await Idle();
                Assert.Same(host, Application.Current.MainWindow);
                Click(window.BtnFinish);
                await Idle();
                Assert.Equal(1, saves);
                Assert.True(config.WizardCompletionKey);
                Assert.Equal(0, initializer.Executions);
                Assert.False(window.IsVisible);
                Assert.Empty(manager.IWizardSteps);
                Assert.True(host.IsVisible);
            }
            finally
            {
                Application.Current.MainWindow = originalMain;
                host.Close();
            }
        });
    }

    [Fact]
    public async Task ClosedBeforeDispatcherCallbackDoesNotBeginSetup()
    {
        await WpfTestHost.Invoke(async () =>
        {
            using var styles = new WizardStyles();
            var manager = Manager(typeof(Later<int>), typeof(Initializer<int>));
            var window = Open(manager);
            var initializer = Assert.IsType<Initializer<int>>(Assert.Single(manager.WizardInitializers));
            window.Close();
            await Idle();
            Assert.Equal(0, initializer.Executions);
            Assert.Empty(manager.IWizardSteps);
        });
    }

    [Fact]
    public async Task BrokenConstructorsAndOrderAreDiagnosedWithoutPublishingAnIncompleteSetup()
    {
        await WpfTestHost.Invoke(async () =>
        {
            using var styles = new WizardStyles();
            var handler = new AssemblyHandler(registeredAssembliesOnly: true);
            handler.RegisterAssembly(new TestModule("normal", () => [typeof(ProbeStep<int>)]));
            var manager = new WizardManager(handler);
            manager.Initialized();
            var previous = manager.IWizardSteps;
            handler.RegisterAssembly(new TestModule("broken", () => [typeof(Broken<int>), typeof(BrokenInitializer<int>)]));
            var config = new WizardWindowConfig();
            var window = Open(manager, config);
            try
            {
                await Idle();
                Assert.Same(previous, manager.IWizardSteps);
                Assert.Single(previous);
                Assert.Equal(Visibility.Visible, window.SetupFailure.Visibility);
                Assert.Contains("broken construction", window.SetupFailureText.Text);
                Assert.Contains("broken ordering", window.SetupFailureText.Text);
                Assert.False(window.BtnFinish.IsEnabled);
                Assert.False(window.BtnNext.IsEnabled);
                Assert.False(config.WizardCompletionKey);
            }
            finally { window.Close(); }
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InitializerOrSaveFailureCannotApproveSetup(bool failInitializer)
    {
        await WpfTestHost.Invoke(async () =>
        {
            using var styles = new WizardStyles();
            var manager = Manager(typeof(ProbeStep<int>), typeof(Initializer<int>));
            var config = new WizardWindowConfig();
            int saves = 0;
            var window = Open(manager, config, () => { saves++; throw new IOException("save failed"); });
            try
            {
                var initializer = Assert.IsType<Initializer<int>>(Assert.Single(manager.WizardInitializers));
                initializer.Fail = failInitializer;
                await Idle();
                Click(window.BtnFinish);
                await Idle();
                Assert.Equal(1, initializer.Executions);
                Assert.Equal(failInitializer ? 0 : 1, saves);
                Assert.False(config.WizardCompletionKey);
                Assert.False(window.BtnFinish.IsEnabled);
                Assert.Contains(failInitializer ? "initializer failed" : "save failed", window.SetupFailureText.Text);
            }
            finally { window.Close(); }
        });
    }

    private static WizardManager Manager(params Type[] types)
    {
        var handler = new AssemblyHandler(registeredAssembliesOnly: true);
        handler.RegisterAssembly(new TestModule("wizard", () => types));
        return new WizardManager(handler);
    }

    private static WizardWindow Open(WizardManager manager, WizardWindowConfig? config = null, Action? save = null, bool runInitializers = true)
    {
        var window = new WizardWindow(runInitializers, manager, config ?? new(), save ?? (() => throw new InvalidOperationException("Unexpected save.")))
        {
            ShowInTaskbar = false, ShowActivated = false, Opacity = 0
        };
        window.Show();
        return window;
    }

    private static async Task Idle() => await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));

    private sealed class WizardStyles : IDisposable
    {
        private readonly ResourceDictionary _styles = new()
        {
            ["ButtonDefault"] = new Style(typeof(Button)), ["ButtonPrimary"] = new Style(typeof(Button))
        };

        public WizardStyles() => Application.Current.Resources.MergedDictionaries.Add(_styles);
        public void Dispose() => Application.Current.Resources.MergedDictionaries.Remove(_styles);
    }

    public sealed class ProbeStep<T> : IWizardStep, INotifyPropertyChanged
    {
        public int Order => 0;
        public string Header => "First";
        public string Description => string.Empty;
        public ICommand? Command => null;
        public bool IsRequired { get; set; }
        public bool RunsBeforeInitializers => true;
        public bool ConfigurationStatus { get; set; } = true;
        public bool HasWindowSubscriber { get; private set; }
        public int Applies { get; private set; }
        public int Refreshes { get; private set; }
        public TaskCompletionSource<bool>? Applying { get; set; }

        public event PropertyChangedEventHandler? PropertyChanged
        {
            add { if (value?.Target is WizardWindow) HasWindowSubscriber = true; }
            remove { if (value?.Target is WizardWindow) HasWindowSubscriber = false; }
        }

        public Task RefreshAsync(CancellationToken cancellationToken = default)
        {
            Refreshes++;
            return Task.CompletedTask;
        }

        public Task<bool> ApplyAsync(CancellationToken cancellationToken = default)
        {
            Applies++;
            return Applying?.Task ?? Task.FromResult(true);
        }
    }

    public sealed class Later<T> : WizardStepBase
    {
        public override string Header => "Second";
        public override string Description => string.Empty;
        public override int Order => 2;
    }

    public sealed class Initializer<T> : IWizardInitializer
    {
        public int Order => 0;
        public bool Fail { get; set; }
        public int Executions { get; private set; }
        public void Initialize(WizardInitializationContext context)
        {
            Executions++;
            if (Fail) throw new InvalidOperationException("initializer failed");
        }
    }

    public sealed class Broken<T> : WizardStepBase
    {
        public Broken() => throw new InvalidOperationException("broken construction");
        public override string Header => "Broken";
        public override string Description => string.Empty;
        public override int Order => 0;
    }

    public sealed class BrokenInitializer<T> : IWizardInitializer
    {
        public int Order => throw new InvalidOperationException("broken ordering");
        public void Initialize(WizardInitializationContext context) { }
    }
}
