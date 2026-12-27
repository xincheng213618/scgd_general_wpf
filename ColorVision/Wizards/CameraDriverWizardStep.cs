using ColorVision.Common.MVVM;
using ColorVision.Engine.Services.Devices.Camera;
using ColorVision.ToolPlugins.CameraDriver;
using ColorVision.UI;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;

namespace ColorVision.Wizards
{
    public sealed class CameraDriverWizardStep : WizardStepBase
    {
        private readonly CameraDriverRow[] _drivers;
        private readonly Action _openWindow;
        private readonly RelayCommand _command;
        private bool _isBusy;
        private bool _reviewCompleted;
        private string _errorMessage = string.Empty;

        public CameraDriverWizardStep() : this(new CameraDriverInstallationService(), CameraDriverWindow.ShowWindow) { }

        internal CameraDriverWizardStep(ICameraDriverInstallationService service, Action openWindow)
        {
            _drivers = CameraDriverRow.Create(service);
            _openWindow = openWindow;
            _command = new RelayCommand(_ => _ = ExecuteAsync(), _ => !IsBusy);
        }

        public override int Order => -850;
        public override string Header => CameraDriverText.Get("Header");
        public override bool RunsBeforeInitializers => true;
        public override bool IsBusy => _isBusy;
        public override bool HasError => !string.IsNullOrEmpty(_errorMessage);
        public override string ErrorMessage => _errorMessage;
        public override ICommand Command => _command;
        public override bool ConfigurationStatus { get => _reviewCompleted || _drivers.Any(driver => driver.Installed); set { } }
        public override string Description => CameraDriverText.Get("Intro") + Environment.NewLine + Environment.NewLine
            + string.Join(Environment.NewLine, _drivers.Select(driver => $"{driver.Name}  ·  {driver.Summary}"));
        public override string ActionText => CameraDriverText.Get("ManageAction");

        public override async Task RefreshAsync(CancellationToken cancellationToken = default)
        {
            if (IsBusy) return;
            _isBusy = true;
            _errorMessage = string.Empty;
            try
            {
                var checks = Task.WhenAll(_drivers.Select(driver => driver.RefreshAsync(cancellationToken)));
                NotifyStateChanged();
                await checks;
                _errorMessage = string.Join(Environment.NewLine, _drivers.Where(driver => driver.Error.Length > 0)
                    .Select(driver => $"{driver.Name}  ·  {driver.Error}"));
            }
            finally { _isBusy = false; NotifyStateChanged(); }
        }

        public override Task<bool> ApplyAsync(CancellationToken cancellationToken = default)
        {
            if (IsBusy) return Task.FromResult(false);
            // Next skips this optional step without downloading or starting an installer.
            _reviewCompleted = true;
            _errorMessage = string.Empty;
            NotifyStateChanged();
            return Task.FromResult(true);
        }

        internal async Task ExecuteAsync()
        {
            if (IsBusy) return;
            _isBusy = true;
            NotifyStateChanged();
            try { _openWindow(); }
            catch (Exception ex) { _errorMessage = ex.Message; return; }
            finally { _isBusy = false; NotifyStateChanged(); }
            await RefreshAsync();
        }

        private void NotifyStateChanged()
        {
            OnPropertyChanged(nameof(IsBusy));
            OnPropertyChanged(nameof(CanContinue));
            OnPropertyChanged(nameof(ConfigurationStatus));
            OnPropertyChanged(nameof(Description));
            OnPropertyChanged(nameof(HasError));
            OnPropertyChanged(nameof(ErrorMessage));
            CommandManager.InvalidateRequerySuggested();
        }
    }
}
