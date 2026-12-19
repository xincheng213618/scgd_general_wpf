using ColorVision.Algorithms;
using ColorVision.Common.Utilities;
using ColorVision.ImageEditor;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.EditorTools.Algorithms;
using System.Collections;
using System.ComponentModel;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ColorVision.UI.Tests;

public sealed class BasicAdjustmentWindowOwnershipTests
{
    [Theory]
    [InlineData("bad")]
    [InlineData("NaN")]
    public async Task FailedNumericBindingCannotApplyTheOldValueAndCanBeCorrected(string draft)
    {
        WindowFixture fixture = WpfTestHost.Invoke(() => new WindowFixture());
        Task? invalidApply = null, repeatedApply = null, correctedApply = null;
        ValidationError? firstError = null;
        object? originalToolTip = null, feedbackToolTip = null;
        try
        {
            long revision = WpfTestHost.Invoke(() => fixture.Context.ImageRevision);
            WpfTestHost.Invoke(() =>
            {
                Assert.IsType<CheckBox>(fixture.Window.FindName("PreviewCheckBox")).IsChecked = false;
                TextBox input = FindNumericTextBox(fixture.Window, "BrightnessSlider");
                BindingExpression binding = input.GetBindingExpression(TextBox.TextProperty)!;
                originalToolTip = input.ToolTip;
                input.SetCurrentValue(TextBox.TextProperty, draft);
                binding.UpdateSource(); // Reproduce the binding state after a failed focus-loss update.
                Assert.Equal(BindingStatus.UpdateSourceError, binding.Status);
                if (draft == "NaN")
                {
                    Assert.False(binding.HasError);
                    Assert.False(Validation.GetHasError(input));
                }
                Assert.Equal(0, fixture.Brightness.Value);
                invalidApply = RaiseApplyAndObserveCompletion(fixture.Window);
            });
            await invalidApply!.WaitAsync(TimeSpan.FromSeconds(5));

            WpfTestHost.Invoke(() =>
            {
                Assert.False(fixture.IsClosed);
                Assert.Equal(1, fixture.Provider.ExecutionCount);
                Assert.Equal(revision, fixture.Context.ImageRevision);
                Assert.Same(fixture.Canonical, fixture.Context.ViewBitmapSource);
                Assert.Same(fixture.Canonical, fixture.View.ImageShow.Source);
                Assert.Null(fixture.Context.FunctionImage);
                TextBox input = FindNumericTextBox(fixture.Window, "BrightnessSlider");
                Assert.Equal(draft, input.Text);
                BindingExpression binding = input.GetBindingExpression(TextBox.TextProperty)!;
                Assert.True(Validation.GetHasError(input));
                firstError = Assert.IsType<ValidationError>(binding.ValidationError);
                Assert.False(string.IsNullOrWhiteSpace(firstError.ErrorContent?.ToString()));
                if (draft == "bad") Assert.Equal("ConversionValidationRule", firstError.RuleInError.GetType().Name);
                feedbackToolTip = input.ToolTip;
                Assert.False(string.IsNullOrWhiteSpace(ToolTipText(feedbackToolTip)));
                repeatedApply = RaiseApplyAndObserveCompletion(fixture.Window);
            });
            await repeatedApply!.WaitAsync(TimeSpan.FromSeconds(5));
            WpfTestHost.Invoke(() =>
            {
                Assert.False(fixture.IsClosed);
                Assert.Equal(1, fixture.Provider.ExecutionCount);
                Assert.Equal(revision, fixture.Context.ImageRevision);
                TextBox input = FindNumericTextBox(fixture.Window, "BrightnessSlider");
                BindingExpression binding = input.GetBindingExpression(TextBox.TextProperty)!;
                Assert.Equal(draft, input.Text);
                Assert.True(Validation.GetHasError(input));
                Assert.NotNull(binding.ValidationError);
                if (draft == "NaN") Assert.Same(firstError, binding.ValidationError);
                else Assert.Equal("ConversionValidationRule", binding.ValidationError.RuleInError.GetType().Name);
                Assert.Same(feedbackToolTip, input.ToolTip);
                Assert.False(string.IsNullOrWhiteSpace(ToolTipText(input.ToolTip)));
                input.SetCurrentValue(TextBox.TextProperty, "30");
                Assert.Equal(0, fixture.Brightness.Value);
                fixture.Provider.OutputPixel = 97;
                correctedApply = RaiseApplyAndObserveCompletion(fixture.Window);
            });
            await correctedApply!.WaitAsync(TimeSpan.FromSeconds(5));
            WpfTestHost.Invoke(() =>
            {
                Assert.Equal(30, fixture.Provider.ParameterValue);
                Assert.True(fixture.IsClosed);
                Assert.Equal(2, fixture.Provider.ExecutionCount);
                Assert.Equal(revision + 1, fixture.Context.ImageRevision);
                Assert.Null(fixture.Context.FunctionImage);
                Assert.True(fixture.Provider.ProducedImage!.IsDisposed);
                TextBox input = FindNumericTextBox(fixture.Window, "BrightnessSlider");
                Assert.False(Validation.GetHasError(input));
                Assert.Null(input.GetBindingExpression(TextBox.TextProperty)!.ValidationError);
                Assert.Equal(originalToolTip, input.ToolTip);
            });
        }
        finally
        {
            try
            {
                if (invalidApply != null) await invalidApply.WaitAsync(TimeSpan.FromSeconds(5));
                if (repeatedApply != null) await repeatedApply.WaitAsync(TimeSpan.FromSeconds(5));
                if (correctedApply != null) await correctedApply.WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally { WpfTestHost.Invoke(fixture.Dispose); }
        }
    }

    [Theory]
    [InlineData("analysis")]
    [InlineData("new-preview")]
    [InlineData("display-selection")]
    public void QueuedSliderChangeCannotReclaimAfterAnotherOperationTakesOver(string takeover)
    {
        WpfTestHost.Invoke(() =>
        {
            using WindowFixture fixture = new();
            ImageAlgorithmPreviewSession? newer = null;
            CancellationTokenSource? analysis = null;
            try
            {
                fixture.Brightness.Value = 10; // Real XAML ValueChanged handler, not a private-handler call.
                switch (takeover)
                {
                    case "analysis":
                        analysis = fixture.BeginAnalysis();
                        break;
                    case "new-preview":
                        newer = ImageAlgorithmPreviewSession.Start(fixture.Context);
                        break;
                    case "display-selection":
                        fixture.Context.SupersedePreviewForDisplaySelection();
                        break;
                }
                AlgorithmInvocationClaim? expected = fixture.CurrentClaim();
                ImageSource displayed = fixture.View.ImageShow.Source;
                int executionCount = fixture.Provider.ExecutionCount;

                RunPendingDebounce(fixture.Window);

                Assert.Equal(expected, fixture.CurrentClaim());
                Assert.Equal(executionCount, fixture.Provider.ExecutionCount);
                Assert.Same(displayed, fixture.View.ImageShow.Source);
                if (analysis != null) Assert.False(analysis.IsCancellationRequested);
                if (newer != null) Assert.True(newer.OwnsHostPreview);
            }
            finally
            {
                newer?.Dispose();
                fixture.ReleaseAnalysis();
                analysis?.Dispose();
            }
        });
    }

    private static TextBox FindNumericTextBox(DependencyObject root, string sliderName)
        => FindNumericTextBoxCore(root, sliderName) ?? throw new InvalidOperationException($"No numeric binding for {sliderName}.");

    private static string ToolTipText(object? value) => value switch
    {
        ToolTip { Content: TextBlock text } => text.Text,
        ToolTip tip => tip.Content?.ToString() ?? string.Empty,
        TextBlock text => text.Text,
        _ => value?.ToString() ?? string.Empty,
    };

    private static TextBox? FindNumericTextBoxCore(DependencyObject root, string sliderName)
    {
        if (root is TextBox text && text.GetBindingExpression(TextBox.TextProperty)?.ParentBinding is Binding binding
            && binding.ElementName == sliderName && binding.Path?.Path == nameof(RangeBase.Value)) return text;
        foreach (object child in LogicalTreeHelper.GetChildren(root))
            if (child is DependencyObject element && FindNumericTextBoxCore(element, sliderName) is TextBox found) return found;
        return null;
    }

    private static Task RaiseApplyAndObserveCompletion(Window window)
    {
        Button apply = FindApplyButton(window) ?? throw new InvalidOperationException("The actual Apply button was not found.");
        Assert.True(apply.IsEnabled);
        SynchronizationContext? previous = SynchronizationContext.Current;
        AsyncVoidCompletionContext observer = new(previous ?? new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        SynchronizationContext.SetSynchronizationContext(observer);
        try
        {
            apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, apply));
            Assert.True(observer.ObservedOperation, "The Apply routed click did not enter its async-void handler.");
            return observer.Completed.Task;
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    private static Button? FindApplyButton(DependencyObject root)
    {
        if (root is Button button && (button.IsDefault || Equals(button.Content, ColorVision.ImageEditor.Properties.Resources.Algorithm_Apply))) return button;
        foreach (object child in LogicalTreeHelper.GetChildren(root))
            if (child is DependencyObject element && FindApplyButton(element) is Button found) return found;
        return null;
    }

    private static void RunPendingDebounce(Window window)
    {
        // Inspect only our debounce adapter to subscribe to its real public Timer.Elapsed event.
        // Restarting that one timer establishes a deterministic gate while the UI transaction
        // still prevents its queued callback from running. No BCL-private event fields or
        // private window handlers are invoked, and no elapsed-time acceptance limit is used.
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        string key = (string)window.GetType().GetField("_debounceKey", instance)!.GetValue(window)!;
        object scheduler = typeof(DebounceTimer).GetField("Scheduler", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        IDictionary entries = (IDictionary)scheduler.GetType().GetField("_entries", instance)!.GetValue(scheduler)!;
        object? entry = entries[key];
        Assert.NotNull(entry);
        object adapter = entry.GetType().GetProperty("Timer", instance | BindingFlags.Public)!.GetValue(entry)!;
        System.Timers.Timer timer = (System.Timers.Timer)adapter.GetType().GetField("_timer", instance)!.GetValue(adapter)!;
        using ManualResetEventSlim callbackQueued = new();
        System.Timers.ElapsedEventHandler elapsed = (_, _) => callbackQueued.Set();
        timer.Stop();
        timer.Elapsed += elapsed;
        try
        {
            timer.Start();
            Assert.True(callbackQueued.Wait(TimeSpan.FromSeconds(5)), "Watchdog: the real debounce timer did not queue its callback.");
        }
        finally
        {
            timer.Stop();
            timer.Elapsed -= elapsed;
        }
        DispatcherFrame frame = new();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private sealed class WindowFixture : IDisposable
    {
        private Guid _analysisInvocation;
        private bool _windowClosed;

        public WindowFixture()
        {
            BasicAdjustmentParameters parameters = new();
            ResourceDictionary resources = Application.Current.Resources;
            resources["TextBox.Small"] = new Style(typeof(TextBox));
            resources["ComboBox.Small"] = new Style(typeof(ComboBox));
            resources["ToolBarBaseStyle"] = new Style(typeof(ToolBar));
            resources["ToolBarImage"] = new Style(typeof(Image));
            resources["BaseStyle"] = new Style(typeof(Control));
            resources["RangeSliderBaseStyle"] = new Style(typeof(HandyControl.Controls.RangeSlider));
            resources["bool2VisibilityConverter"] = new BooleanToVisibilityConverter();
            resources["GlobalBackground"] = Brushes.White;
            AlgorithmCatalog catalog = new();
            catalog.Register(new AlgorithmDescriptor(StandardAlgorithmIds.BasicAdjustment, new AlgorithmVersion(1, 0, 0),
                "basic", "test", "Window ownership boundary", parameters.GetType(),
                new AlgorithmParameterSchema(parameters.SchemaVersion, Array.Empty<AlgorithmParameterField>(), AlgorithmJson.ToElement(parameters)),
                new HashSet<AlgorithmImageFormat> { AlgorithmImageFormat.Gray8 },
                AlgorithmHostCapabilities.Interactive | AlgorithmHostCapabilities.Local,
                OutputFormats: new HashSet<AlgorithmImageFormat> { AlgorithmImageFormat.Gray8 }));
            Provider = new ImmediatePreviewProvider();
            AlgorithmRuntime runtime = new(catalog, [Provider], new ImmediateScheduler());
            View = new ImageView(runtime);
            Canonical = new WriteableBitmap(4, 2, 96, 96, PixelFormats.Gray8, null);
            Canonical.WritePixels(new Int32Rect(0, 0, 4, 2), new byte[] { 0, 1, 2, 3, 4, 5, 6, 7 }, 4, 0);
            View.SetImageSource(Canonical, enableEditorImageServices: false, configureDefaultLayerController: false);
            Context = View.EditorContext.ProcessingContext;
            Window? window = null;
            WaitForSourcePublication(() => window = new BasicAdjustmentWindow(Context));
            Window = Assert.IsAssignableFrom<Window>(window);
            Window.Closed += (_, _) => _windowClosed = true;
            Brightness = Assert.IsAssignableFrom<RangeBase>(Window.FindName("BrightnessSlider"));
            Assert.Equal(1, Provider.ExecutionCount);
        }

        public ImmediatePreviewProvider Provider { get; }
        public ImageView View { get; }
        public ImageProcessingContext Context { get; }
        public WriteableBitmap Canonical { get; }
        public Window Window { get; }
        public RangeBase Brightness { get; }
        public bool IsClosed => _windowClosed;

        private void WaitForSourcePublication(Action start)
        {
            bool published = false;
            DispatcherFrame frame = new();
            DependencyPropertyDescriptor sourceProperty = DependencyPropertyDescriptor.FromProperty(Image.SourceProperty, typeof(DrawCanvas))!;
            EventHandler sourceChanged = (_, _) =>
            {
                if (View.ImageShow.Source is not BitmapSource bitmap || bitmap.Format != PixelFormats.Gray8) return;
                byte[] pixel = new byte[1];
                bitmap.CopyPixels(new Int32Rect(0, 0, 1, 1), pixel, 1, 0);
                if (pixel[0] != 77) return;
                published = true;
                frame.Continue = false;
            };
            DispatcherTimer watchdog = new(DispatcherPriority.Send) { Interval = TimeSpan.FromSeconds(5) };
            EventHandler watchdogElapsed = (_, _) => frame.Continue = false;
            sourceProperty.AddValueChanged(View.ImageShow, sourceChanged);
            watchdog.Tick += watchdogElapsed;
            try
            {
                start();
                if (!published)
                {
                    watchdog.Start();
                    Dispatcher.PushFrame(frame);
                }
                Assert.True(published, "Watchdog: the requested preview did not publish its bitmap Source.");
            }
            finally
            {
                watchdog.Stop();
                watchdog.Tick -= watchdogElapsed;
                sourceProperty.RemoveValueChanged(View.ImageShow, sourceChanged);
            }
        }

        public AlgorithmInvocationClaim? CurrentClaim()
            => Context.AlgorithmRuntime.InvocationCoordinator.TryGetCurrent(new AlgorithmInvocationScope(Context.DocumentInstanceId, Context.ImageRevision), out AlgorithmInvocationClaim claim) ? claim : null;

        public CancellationTokenSource BeginAnalysis()
        {
            _analysisInvocation = Guid.NewGuid();
            return ImageAlgorithmAnalysisSession.Begin(Context, Context.DocumentInstanceId, Context.ImageRevision, Guid.NewGuid(), _analysisInvocation);
        }

        public void ReleaseAnalysis() => ImageAlgorithmAnalysisSession.Release(Context, _analysisInvocation);

        public void Dispose()
        {
            if (!_windowClosed) Window.Close();
            ReleaseAnalysis();
            View.Dispose();
        }
    }

    private sealed class ImmediateScheduler : IAlgorithmExecutionScheduler
    {
        public ValueTask<AlgorithmResult> ScheduleAsync(AlgorithmProviderMetadata metadata,
            Func<CancellationToken, ValueTask<AlgorithmResult>> operation, CancellationToken cancellationToken)
            => operation(cancellationToken);
    }

    private sealed class ImmediatePreviewProvider : IImageAlgorithmProvider, IAlgorithmDescriptorSupport
    {
        public int ExecutionCount { get; private set; }
        public byte OutputPixel { get; set; } = 77;
        public double ParameterValue { get; private set; }
        public AlgorithmImageBuffer? ProducedImage { get; private set; }

        public AlgorithmProviderMetadata Metadata { get; } = new("test.preview-window", "Window ownership provider",
            AlgorithmProviderKind.Cpu, AlgorithmExecutionPlane.Local, 1,
            AlgorithmHostCapabilities.Interactive | AlgorithmHostCapabilities.Local,
            new HashSet<AlgorithmImageFormat> { AlgorithmImageFormat.Gray8 });

        public bool CanExecuteDescriptor(AlgorithmDescriptor descriptor, out string? reason)
        {
            reason = descriptor.Id == StandardAlgorithmIds.BasicAdjustment ? null : "wrong algorithm";
            return reason == null;
        }

        public bool CanExecute(AlgorithmDescriptor descriptor, IReadOnlyList<AlgorithmInput> inputs, out string? reason)
            => CanExecuteDescriptor(descriptor, out reason);

        public ValueTask<AlgorithmResult> ExecuteAsync(AlgorithmExecutionContext context, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ExecutionCount++;
            ParameterValue = Assert.IsType<BasicAdjustmentParameters>(context.Parameters).Brightness;
            ProducedImage = new AlgorithmImageBuffer(4, 2, 4, AlgorithmImageFormat.Gray8, Enumerable.Repeat(OutputPixel, 8).ToArray());
            AlgorithmImageArtifact image = new("image", "primary", ProducedImage);
            return ValueTask.FromResult(new AlgorithmResult
            {
                InvocationId = context.Invocation.InvocationId,
                AlgorithmId = context.Descriptor.Id,
                AlgorithmVersion = context.Descriptor.Version,
                Status = AlgorithmResultStatus.Succeeded,
                Artifacts = [image],
            });
        }
    }

    private sealed class AsyncVoidCompletionContext(SynchronizationContext inner) : SynchronizationContext
    {
        private int _activeOperations;
        private int _startedOperations;
        public TaskCompletionSource<bool> Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool ObservedOperation => Volatile.Read(ref _startedOperations) != 0;

        public override void OperationStarted()
        {
            Interlocked.Increment(ref _startedOperations);
            Interlocked.Increment(ref _activeOperations);
            inner.OperationStarted();
        }

        public override void OperationCompleted()
        {
            try { inner.OperationCompleted(); }
            finally { if (Interlocked.Decrement(ref _activeOperations) == 0) Completed.TrySetResult(true); }
        }

        public override void Post(SendOrPostCallback callback, object? state) => inner.Post(callback, state);
        public override void Send(SendOrPostCallback callback, object? state) => inner.Send(callback, state);
        public override SynchronizationContext CreateCopy() => this;
    }
}
