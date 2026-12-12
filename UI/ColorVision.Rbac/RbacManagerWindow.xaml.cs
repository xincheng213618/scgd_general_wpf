#pragma warning disable CA1822
using ColorVision.Common.MVVM;
using ColorVision.Database;
using ColorVision.Rbac.Dtos;
using ColorVision.Rbac.Services;
using ColorVision.Themes;
using ColorVision.Themes.Controls;
using ColorVision.UI.Authorizations;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace ColorVision.Rbac
{
    /// <summary>
    /// 用户资料、应用使用情况和流程执行概览。
    /// </summary>
    public partial class RbacManagerWindow : Window, INotifyPropertyChanged, IDisposable
    {
        private const int ActivityDayCount = 364;
        private readonly DispatcherTimer _runtimeTimer;
        private CancellationTokenSource? _statisticsCancellation;
        private readonly Authorization _authorization;
        private EventHandler? _mysqlConnectionChangedHandler;
        private bool _disposed;

        public event PropertyChangedEventHandler? PropertyChanged;

        public RbacManager Manager { get; }
        public RbacManagerConfig Config => Manager.Config;
        public RelayCommand LoginCommand => Manager.LoginCommand;
        public RelayCommand EditCommand => Manager.EditCommand;
        public RelayCommand OpenUserManagerCommand => Manager.OpenUserManagerCommand;

        public ObservableCollection<UserCenterActivityDay> ActivityDays { get; } = new();

        private LoginResultDto? Account => Manager.IsUserLoggedIn() ? Config.LoginResult : null;
        public bool IsAdminUser => _authorization.PermissionMode <= PermissionMode.Administrator;
        public Visibility AdminButtonVisibility => IsAdminUser ? Visibility.Visible : Visibility.Collapsed;
        public Visibility LoggedInButtonVisibility => Manager.IsUserLoggedIn() ? Visibility.Visible : Visibility.Collapsed;
        public Visibility LoginButtonVisibility => Manager.IsUserLoggedIn() ? Visibility.Collapsed : Visibility.Visible;
        public string DeviceName => Environment.MachineName;
        public string CurrentUserDisplay => Account?.User.Username.Trim() ?? DisplayText.Get("本机模式");
        public string UserIdDisplay => Account?.User.Id.ToString(CultureInfo.CurrentCulture) ?? "--";
        public string StatusDisplay => Account is { } login
            ? DisplayText.Get(login.User.IsEnable ? "已登录" : "已停用")
            : DisplayText.Get("未登录");
        public string PermissionModeDisplay => UserCenterText.GetPermissionModeName(_authorization.PermissionMode);
        public string UserRoleDisplay => Account?.Roles is { Count: > 0 } roles ? string.Join(" · ", roles.Select(role => role.Name)) : "--";
        public string ProfileSubtitle => Account == null ? DisplayText.Get("未登录，可直接使用") : StatusDisplay;
        public string AccountUpdatedDisplay => Account?.User.UpdatedAt is { Year: > 1 } updated
            ? updated.ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture) : "--";

        public string CurrentSessionDisplay { get => _currentSessionDisplay; private set => SetField(ref _currentSessionDisplay, value); }
        private string _currentSessionDisplay = "--";
        public string TotalRunTimeDisplay { get => _totalRunTimeDisplay; private set => SetField(ref _totalRunTimeDisplay, value); }
        private string _totalRunTimeDisplay = "--";
        public string LaunchCountDisplay => Math.Max(0, Config.ApplicationLaunchCount).ToString("N0", CultureInfo.CurrentCulture);
        public string FirstLaunchDisplay => Config.FirstApplicationLaunchAt?.ToString("yyyy-MM-dd", CultureInfo.CurrentCulture) ?? DisplayText.Get("本次开始记录");
        public string LastLaunchDisplay => Config.LastApplicationLaunchAt?.ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture) ?? "--";

        public string TotalFlowCountDisplay { get => _totalFlowCountDisplay; private set => SetField(ref _totalFlowCountDisplay, value); }
        private string _totalFlowCountDisplay = "--";
        public string Last7DayFlowCountDisplay { get => _last7DayFlowCountDisplay; private set => SetField(ref _last7DayFlowCountDisplay, value); }
        private string _last7DayFlowCountDisplay = "--";
        public string CompletionRateDisplay { get => _completionRateDisplay; private set => SetField(ref _completionRateDisplay, value); }
        private string _completionRateDisplay = "--";
        public string AverageFlowDurationDisplay { get => _averageFlowDurationDisplay; private set => SetField(ref _averageFlowDurationDisplay, value); }
        private string _averageFlowDurationDisplay = "--";
        public string BusiestDayDisplay { get => _busiestDayDisplay; private set => SetField(ref _busiestDayDisplay, value); }
        private string _busiestDayDisplay = "--";
        public string ActiveDaysDisplay { get => _activeDaysDisplay; private set => SetField(ref _activeDaysDisplay, value); }
        private string _activeDaysDisplay = "--";
        public string ActivityRangeDisplay { get => _activityRangeDisplay; private set => SetField(ref _activityRangeDisplay, value); }
        private string _activityRangeDisplay = string.Empty;
        public string ActivitySummaryDisplay { get => _activitySummaryDisplay; private set => SetField(ref _activitySummaryDisplay, value); }
        private string _activitySummaryDisplay = DisplayText.Get("正在读取流程活动…");
        public string StatisticsStatusDisplay { get => _statisticsStatusDisplay; private set => SetField(ref _statisticsStatusDisplay, value); }
        private string _statisticsStatusDisplay = string.Empty;
        public Visibility StatisticsStatusVisibility => string.IsNullOrWhiteSpace(StatisticsStatusDisplay) ? Visibility.Collapsed : Visibility.Visible;
        public bool IsStatisticsLoading { get => _isStatisticsLoading; private set => SetField(ref _isStatisticsLoading, value); }
        private bool _isStatisticsLoading;

        public RbacManagerWindow()
        {
            Manager = RbacManager.GetInstance();
            _authorization = Authorization.Instance;
            InitializeComponent();
            this.ApplyCaption();
            _runtimeTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => RefreshRuntimeMetrics(), Dispatcher);
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            // CenterOwner may place the window beyond the taskbar on a small or scaled display.
            var work = System.Windows.Forms.Screen.FromHandle(new WindowInteropHelper(this).Handle).WorkingArea;
            var dpi = VisualTreeHelper.GetDpi(this);
            var bounds = this.GetWindowRectInPixel();
            double width = Math.Min(Width, Math.Floor(work.Width / dpi.DpiScaleX) - 16);
            double height = Math.Min(Height, Math.Floor(work.Height / dpi.DpiScaleY) - 16);
            MinWidth = Math.Min(MinWidth, width);
            MinHeight = Math.Min(MinHeight, height);
            Width = width;
            Height = height;
            double pixelWidth = Math.Ceiling(width * dpi.DpiScaleX);
            double pixelHeight = Math.Ceiling(height * dpi.DpiScaleY);
            double left = Math.Clamp(bounds.Left + (bounds.Width - pixelWidth) / 2, work.Left, work.Right - pixelWidth);
            double top = Math.Clamp(bounds.Top + (bounds.Height - pixelHeight) / 2, work.Top, work.Bottom - pixelHeight);
            this.MoveWindow(left, top, width, height);
        }

        private void Content_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (!e.WidthChanged)
                return;
            bool narrow = e.NewSize.Width < 540;
            Grid.SetRow(AccountActions, narrow ? 1 : 0);
            Grid.SetColumn(AccountActions, narrow ? 0 : 1);
            Grid.SetColumnSpan(AccountActions, narrow ? 2 : 1);
            AccountActions.MaxWidth = narrow ? e.NewSize.Width : e.NewSize.Width - 175;
            Details.Columns = narrow ? 1 : 2;
            DateRangeInline.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
            DateRangeBelow.Visibility = narrow ? Visibility.Visible : Visibility.Collapsed;
        }

        private void OnPropertyChanged([System.Runtime.CompilerServices.CallerMemberName] string? propertyName = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

        private void SetField<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? propertyName = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value))
                return;
            field = value;
            OnPropertyChanged(propertyName);
            if (propertyName == nameof(StatisticsStatusDisplay))
                OnPropertyChanged(nameof(StatisticsStatusVisibility));
        }

        private void Window_Initialized(object sender, EventArgs e)
        {
            DataContext = this;

            Config.PropertyChanged += Config_PropertyChanged;
            _authorization.PermissionModeChanged += Authorization_PermissionModeChanged;
            Loaded += Window_Loaded;
            Closed += Window_Closed;
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            RefreshRuntimeMetrics();
            _runtimeTimer.Start();
            _mysqlConnectionChangedHandler = (_, _) => Dispatcher.BeginInvoke(RefreshStatisticsAsync);
            MySqlControl.GetInstance().MySqlConnectChanged += _mysqlConnectionChangedHandler;
            await RefreshStatisticsAsync();
        }

        private void Window_Closed(object? sender, EventArgs e) => Dispose();

        private void OpenActivation_Click(object sender, RoutedEventArgs e) => new Activation.ActivationWindow { Owner = this }.ShowDialog();

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _runtimeTimer.Stop();
            _statisticsCancellation?.Cancel();
            _statisticsCancellation?.Dispose();
            Config.PropertyChanged -= Config_PropertyChanged;
            _authorization.PermissionModeChanged -= Authorization_PermissionModeChanged;
            if (_mysqlConnectionChangedHandler != null)
                MySqlControl.GetInstance().MySqlConnectChanged -= _mysqlConnectionChangedHandler;
            GC.SuppressFinalize(this);
        }

        private void Authorization_PermissionModeChanged(object? sender, EventArgs e)
        {
            OnPropertyChanged(nameof(PermissionModeDisplay));
            OnPropertyChanged(nameof(IsAdminUser));
            OnPropertyChanged(nameof(AdminButtonVisibility));
        }

        private void Config_PropertyChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName != nameof(RbacManagerConfig.LoginResult))
                return;
            OnPropertyChanged(nameof(Config));
            OnPropertyChanged(nameof(CurrentUserDisplay));
            OnPropertyChanged(nameof(UserIdDisplay));
            OnPropertyChanged(nameof(UserRoleDisplay));
            OnPropertyChanged(nameof(StatusDisplay));
            OnPropertyChanged(nameof(ProfileSubtitle));
            OnPropertyChanged(nameof(AccountUpdatedDisplay));
            OnPropertyChanged(nameof(LoggedInButtonVisibility));
            OnPropertyChanged(nameof(LoginButtonVisibility));
        }

        private void RefreshRuntimeMetrics()
        {
            CurrentSessionDisplay = FormatDuration(ApplicationUsageTracker.GetCurrentSessionDuration());
            TotalRunTimeDisplay = FormatDuration(ApplicationUsageTracker.GetTotalRunDuration());
            OnPropertyChanged(nameof(LaunchCountDisplay));
            OnPropertyChanged(nameof(FirstLaunchDisplay));
            OnPropertyChanged(nameof(LastLaunchDisplay));
        }

        private async Task RefreshStatisticsAsync()
        {
            _statisticsCancellation?.Cancel();
            _statisticsCancellation?.Dispose();
            _statisticsCancellation = new CancellationTokenSource();
            var cancellationToken = _statisticsCancellation.Token;
            IsStatisticsLoading = true;
            StatisticsStatusDisplay = string.Empty;

            var today = DateTime.Now.Date;
            var startDate = today.AddDays(-(ActivityDayCount - 1));
            ActivityRangeDisplay = $"{startDate:yyyy-MM-dd} — {today:yyyy-MM-dd}";
            try
            {
                var snapshot = await UserCenterStatisticsService.QueryAsync(startDate, today.AddDays(1), cancellationToken);
                ApplyStatistics(snapshot, startDate, today);
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                if (!cancellationToken.IsCancellationRequested)
                    IsStatisticsLoading = false;
            }
        }

        private void ApplyStatistics(UserCenterStatisticsSnapshot snapshot, DateTime startDate, DateTime today)
        {
            var summary = UserCenterStatisticsPresenter.Build(snapshot, startDate, today, ActivityDayCount);
            ActivityDays.Clear();
            foreach (var activityDay in summary.ActivityDays)
                ActivityDays.Add(activityDay);

            if (!summary.IsAvailable)
            {
                TotalFlowCountDisplay = "--";
                Last7DayFlowCountDisplay = "--";
                CompletionRateDisplay = "--";
                AverageFlowDurationDisplay = "--";
                BusiestDayDisplay = "--";
                ActiveDaysDisplay = "--";
                ActivitySummaryDisplay = DisplayText.Get("等待业务数据库连接");
                StatisticsStatusDisplay = DisplayText.Get(summary.StatusMessage);
                return;
            }

            TotalFlowCountDisplay = summary.TotalExecutionCount.ToString("N0", CultureInfo.CurrentCulture);
            Last7DayFlowCountDisplay = summary.RecentExecutionCount.ToString("N0", CultureInfo.CurrentCulture);
            CompletionRateDisplay = summary.RecentCompletionRatePercent.HasValue ? $"{summary.RecentCompletionRatePercent:0.#}%" : "--";
            AverageFlowDurationDisplay = summary.AverageDurationMs.HasValue ? FormatFlowDuration(summary.AverageDurationMs.Value) : "--";
            BusiestDayDisplay = summary.BusiestDay is { } busiestDay
                ? DisplayText.Format($"{busiestDay.Date:MM-dd} · {busiestDay.ExecutionCount:N0} 次")
                : DisplayText.Get("暂无流程");
            ActiveDaysDisplay = DisplayText.Format($"{summary.ActiveDayCount} / {ActivityDayCount} 天");
            ActivitySummaryDisplay = DisplayText.Format($"近一年共执行 {summary.PeriodExecutionCount:N0} 次流程");
        }

        private static string FormatDuration(TimeSpan duration)
        {
            duration = duration < TimeSpan.Zero ? TimeSpan.Zero : duration;
            if (duration.TotalDays >= 1)
                return DisplayText.Format($"{(int)duration.TotalDays} 天 {duration.Hours} 小时");
            if (duration.TotalHours >= 1)
                return DisplayText.Format($"{(int)duration.TotalHours} 小时 {duration.Minutes} 分");
            if (duration.TotalMinutes >= 1)
                return DisplayText.Format($"{(int)duration.TotalMinutes} 分 {duration.Seconds} 秒");
            return DisplayText.Format($"{duration.Seconds} 秒");
        }

        private static string FormatFlowDuration(double milliseconds)
        {
            if (milliseconds >= 60_000)
                return $"{TimeSpan.FromMilliseconds(milliseconds):mm\\:ss}";
            if (milliseconds >= 1_000)
                return DisplayText.Format($"{milliseconds / 1_000:0.#} 秒");
            return DisplayText.Format($"{milliseconds:0} 毫秒");
        }

        private void BtnRefreshStatistics_Click(object sender, RoutedEventArgs e) => _ = RefreshStatisticsAsync();

        private void BtnChangePassword_Click(object sender, RoutedEventArgs e)
        {
            if (!Manager.IsUserLoggedIn())
                return;
            var window = new ChangePasswordWindow(Config.LoginResult!.User!.Id)
            {
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
            };
            window.ShowDialog();
        }

        private async void BtnLogout_Click(object sender, RoutedEventArgs e) => await Manager.LogoutAsync(this);
    }
}
