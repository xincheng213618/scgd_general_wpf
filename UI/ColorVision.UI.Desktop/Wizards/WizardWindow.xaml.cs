#pragma warning disable CA1805
using ColorVision.Themes;
using log4net;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;

namespace ColorVision.UI.Desktop.Wizards
{
    /// <summary>
    /// WizardWindow.xaml interaction logic.
    /// </summary>
    public partial class WizardWindow : Window
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(WizardWindow));

        public static WizardWindowConfig WindowConfig => WizardWindowConfig.Instance;

        private readonly WizardManager _manager;
        private readonly WizardWindowConfig _configuration;
        private readonly Action _saveConfigs;
        private WizardSession? _session;
        private List<IWizardStep> Steps => _session!.Steps;
        private int _currentStepIndex;
        private INotifyPropertyChanged? _observedStep;
        private bool _initializersRun;
        private bool _isTransitioning;
        private bool _closed;
        private bool _failed;
        private bool Inactive => _closed || _failed || Dispatcher.HasShutdownStarted;

        public WizardWindow() : this(runInitializers: true) { }

        public WizardWindow(bool runInitializers)
            : this(runInitializers, WizardManager.GetInstance(), WindowConfig, () => ConfigHandler.GetInstance().SaveConfigs()) { }

        internal WizardWindow(bool runInitializers, WizardManager manager, WizardWindowConfig configuration, Action saveConfigs)
        {
            _manager = manager;
            _configuration = configuration;
            _saveConfigs = saveConfigs;
            _initializersRun = !runInitializers;
            InitializeComponent();
            this.ApplyCaption();
            configuration.SetWindow(this);
        }

        private void Window_Initialized(object sender, EventArgs e)
        {
            BtnPrevious.IsEnabled = BtnNext.IsEnabled = BtnFinish.IsEnabled = false;
            try
            {
                _session = _manager.CreateSession();
                ListWizard.ItemsSource = Steps;
            }
            catch (Exception ex)
            {
                ShowSetupFailure(ex);
                return;
            }

            Dispatcher.BeginInvoke(new Action(async () => await NavigateAsync(async () =>
            {
                if (!_initializersRun && !Steps.Any(step => step.RunsBeforeInitializers) && RunInitializers())
                    return;
                if (Steps.Count == 0)
                {
                    ShowSetupFailure(new InvalidOperationException(Properties.Resources.Wizard_Steps));
                    return;
                }
                await ShowCurrentStepAsync();
            })), DispatcherPriority.Loaded);
        }

        private bool RunInitializers()
        {
            _initializersRun = true;
            bool isFirstRun = !_configuration.WizardCompletionKey;
            foreach (var initializer in _session!.Initializers)
            {
                var context = new WizardInitializationContext(this, isFirstRun);
                try { initializer.Initialize(context); }
                catch (Exception ex)
                {
                    throw new InvalidOperationException($"{initializer.GetType().FullName}: {ex.GetBaseException().Message}", ex);
                }
                if (Inactive) return true;
                if (context.SkipRequested)
                {
                    SaveCompletion(true);
                    CompleteWizard();
                    return true;
                }
            }
            return false;
        }

        protected override void OnClosed(EventArgs e)
        {
            _closed = true;
            ObserveStep(null);
            if (_session != null) _manager.Release(_session);
            _session = null;
            ListWizard.ItemsSource = null;
            BorderContent.DataContext = null;
            base.OnClosed(e);
        }

        private void ShowSetupFailure(Exception error)
        {
            log.Error("Wizard setup failed.", error);
            if (Inactive) return;
            _failed = true;
            ObserveStep(null);
            BtnPrevious.IsEnabled = BtnNext.IsEnabled = BtnFinish.IsEnabled = false;
            RequiredStepHint.Visibility = BorderContent.Visibility = Visibility.Collapsed;
            string details = error is AggregateException aggregate
                ? string.Join(Environment.NewLine, aggregate.InnerExceptions.Select(item => item.Message))
                : error.Message;
            SetupFailureText.Text = $"{Properties.Resources.Wizard_SetupInterrupted}{Environment.NewLine}{Environment.NewLine}{details}";
            SetupFailure.Visibility = Visibility.Visible;
        }

        private async Task NavigateAsync(Func<Task> navigate)
        {
            if (Inactive || _isTransitioning) return;
            _isTransitioning = true;
            try
            {
                BtnPrevious.IsEnabled = BtnNext.IsEnabled = BtnFinish.IsEnabled = false;
                await navigate();
            }
            catch (Exception ex) { ShowSetupFailure(ex); }
            finally
            {
                _isTransitioning = false;
                UpdateNavigationState();
            }
        }

        private async Task ShowCurrentStepAsync()
        {
            if (Inactive || Steps.Count == 0) return;
            IWizardStep currentStep = Steps[_currentStepIndex];
            ObserveStep(currentStep);
            BorderContent.DataContext = currentStep;
            ListWizard.SelectedIndex = _currentStepIndex;
            ListWizard.ScrollIntoView(currentStep);
            WizardProgress.Value = (_currentStepIndex + 1) * 100.0 / Steps.Count;
            StepProgressText.Text = string.Format(Properties.Resources.Wizard_StepProgressFormat, _currentStepIndex + 1, Steps.Count);
            UpdateNavigationState();
            if (Inactive) return;
            try { await currentStep.RefreshAsync(); }
            catch (Exception ex)
            {
                log.Warn($"Wizard step refresh failed: {currentStep.GetType().FullName}", ex);
            }
            if (!Inactive)
                await Dispatcher.InvokeAsync(() => { if (!Inactive) CurrentStepTitle.Focus(); }, DispatcherPriority.Input);
        }

        private void ObserveStep(IWizardStep? step)
        {
            if (_observedStep != null)
            {
                try { _observedStep.PropertyChanged -= CurrentStep_PropertyChanged; }
                catch (Exception ex) { log.Warn($"Wizard step detach failed: {_observedStep.GetType().FullName}", ex); }
            }

            _observedStep = step as INotifyPropertyChanged;
            if (_observedStep != null)
                _observedStep.PropertyChanged += CurrentStep_PropertyChanged;
        }

        private void CurrentStep_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (Dispatcher.CheckAccess()) UpdateNavigationState();
            else if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(new Action(UpdateNavigationState));
        }

        private void UpdateNavigationState()
        {
            if (Inactive || Steps.Count == 0) return;
            try
            {
                var currentStep = Steps[_currentStepIndex];
                bool canNavigate = !_isTransitioning && currentStep.CanContinue;
                BtnPrevious.IsEnabled = !_isTransitioning && _currentStepIndex > 0;
                BtnNext.IsEnabled = BtnFinish.IsEnabled = canNavigate;
                RequiredStepHint.Visibility = currentStep.IsRequired && !currentStep.ConfigurationStatus
                    ? Visibility.Visible : Visibility.Collapsed;
                bool isLastStep = _currentStepIndex == Steps.Count - 1;
                BtnNext.Visibility = isLastStep ? Visibility.Collapsed : Visibility.Visible;
                BtnFinish.Visibility = isLastStep ? Visibility.Visible : Visibility.Collapsed;
            }
            catch (Exception ex) { ShowSetupFailure(ex); }
        }

        private async Task<bool> ApplyCurrentStepAsync()
        {
            var step = Steps[_currentStepIndex];
            if (!step.CanContinue) return false;
            try
            {
                bool applied = await step.ApplyAsync();
                return applied && !Inactive;
            }
            catch (Exception ex)
            {
                log.Error($"Wizard step apply failed: {step.GetType().FullName}", ex);
                if (!Inactive) MessageBox.Show(this, ex.Message, "ColorVision", MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }
        }

        private async void Previous_Click(object sender, RoutedEventArgs e) => await NavigateAsync(async () =>
        {
            if (_currentStepIndex <= 0) return;
            _currentStepIndex--;
            await ShowCurrentStepAsync();
        });

        private async void Next_Click(object sender, RoutedEventArgs e) => await NavigateAsync(async () =>
        {
            if (_currentStepIndex >= Steps.Count - 1 || !await ApplyCurrentStepAsync()) return;
            int nextStepIndex = _currentStepIndex + 1;
            if (!_initializersRun && ShouldRunInitializersBefore(nextStepIndex) && RunInitializers()) return;
            _currentStepIndex = nextStepIndex;
            await ShowCurrentStepAsync();
        });

        private bool ShouldRunInitializersBefore(int nextStepIndex)
        {
            if (nextStepIndex >= Steps.Count || Steps[nextStepIndex].RunsBeforeInitializers)
                return false;

            return Steps
                .Take(nextStepIndex)
                .Where(step => step.RunsBeforeInitializers)
                .All(step => step.ConfigurationStatus);
        }

        private async Task<bool> EnsureRequiredStepsAsync()
        {
            if (Inactive || Steps.Count == 0) return false;
            int required = Steps.FindIndex(step => step.IsRequired && !step.ConfigurationStatus);
            if (required < 0) return true;
            _currentStepIndex = required;
            await ShowCurrentStepAsync();
            return false;
        }

        private async void ConfigurationComplete_Click(object sender, RoutedEventArgs e) => await NavigateAsync(async () =>
        {
            if (!await EnsureRequiredStepsAsync() || !await ApplyCurrentStepAsync()) return;
            // An awaited step can invalidate an earlier prerequisite. Only optional items may be skipped.
            if (!await EnsureRequiredStepsAsync()) return;
            if (!_initializersRun && (RunInitializers() || !await EnsureRequiredStepsAsync())) return;

            bool complete = Steps.All(step => step.ConfigurationStatus);
            SaveCompletion(complete);
            if (!complete)
            {
                if (Inactive || MessageBox.Show(this, Properties.Resources.SkipIncompleteConfigPrompt,
                    "ColorVision", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                if (!await EnsureRequiredStepsAsync()) return;
                SaveCompletion(true);
            }
            CompleteWizard();
        });

        private void SaveCompletion(bool complete)
        {
            if (Inactive) return;
            bool previous = _configuration.WizardCompletionKey;
            try
            {
                _configuration.WizardCompletionKey = complete;
                _saveConfigs();
            }
            catch
            {
                _configuration.WizardCompletionKey = previous;
                throw;
            }
        }

        private void CompleteWizard()
        {
            if (Inactive) return;
            if (Application.Current.MainWindow == this)
            {
                Process.Start(Application.ResourceAssembly.Location.Replace(".dll", ".exe"));
                Application.Current.Shutdown();
            }
            else
            {
                Close();
            }
        }
    }
}
