using log4net;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace ProjectKB.Auth
{
    /// <summary>
    /// ProjectKB 插件内权限管理器
    /// 管理员登录/登出、空闲超时自动登出
    /// </summary>
    public class KBAuthManager
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(KBAuthManager));

        private static KBAuthManager? _instance;
        private static readonly object _locker = new();
        public static KBAuthManager GetInstance() { lock (_locker) { _instance ??= new KBAuthManager(); return _instance; } }

        private DispatcherTimer? _idleTimer;
        private readonly KBAuthConfig _config;

        /// <summary>
        /// 当前是否为管理员模式
        /// </summary>
        public bool IsAdmin
        {
            get => _isAdmin;
            private set
            {
                if (_isAdmin == value) return;
                _isAdmin = value;
                IsAdminChanged?.Invoke(this, EventArgs.Empty);
                CommandManager.InvalidateRequerySuggested();
            }
        }
        private bool _isAdmin;

        public string AdminUserName => _config.AdminUserName;
        internal string? LoadError => _config.LoadError;

        public bool IsPermissionControlEnabled
        {
            get => _config.EnablePermissionControl;
            set
            {
                if (_config.EnablePermissionControl == value || !_config.TrySetPermissionControl(value)) return;

                IsAdmin = false;
                StopIdleTimer();
                IsAdminChanged?.Invoke(this, EventArgs.Empty);
                CommandManager.InvalidateRequerySuggested();
            }
        }

        public bool HasAdminAccess => !IsPermissionControlEnabled || IsAdmin;

        /// <summary>
        /// 权限状态变更事件
        /// </summary>
        public event EventHandler? IsAdminChanged;

        /// <summary>
        /// 登出时触发（用于显示提示）
        /// </summary>
        public event EventHandler? AutoLoggedOut;

        public KBAuthManager()
        {
            _config = KBAuthConfig.Instance;
            _config.EnsureInitialized();
        }

        /// <summary>
        /// 登录（验证密码）
        /// </summary>
        public bool Login(string userName, string password)
        {
            if (_config.VerifyCredentials(userName, password))
            {
                IsAdmin = true;
                if (IsPermissionControlEnabled)
                {
                    StartIdleTimer();
                    ResetIdleTimer();
                }
                log.Info($"管理员登录成功：{userName}");
                return true;
            }

            log.Warn($"管理员登录失败：账号或密码错误，账号：{userName}");
            return false;
        }

        /// <summary>
        /// 兼容旧调用：仅验证当前管理员密码。
        /// </summary>
        public bool Login(string password)
        {
            return Login(_config.AdminUserName, password);
        }

        public bool RequireAdmin(Window? owner = null)
        {
            if (LoadError is string error)
            {
                string title = DisplayText.Get("键盘权限配置");
                if (owner != null) MessageBox.Show(owner, error, title, MessageBoxButton.OK, MessageBoxImage.Error);
                else MessageBox.Show(error, title, MessageBoxButton.OK, MessageBoxImage.Error);
                return false;
            }
            if (!IsPermissionControlEnabled)
                return true;

            if (IsAdmin)
            {
                ResetIdleTimer();
                return true;
            }

            Window? loginOwner = owner ?? Application.Current?.GetActiveWindow();
            var loginWindow = new KBLoginWindow
            {
                Owner = loginOwner,
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            return loginWindow.ShowDialog() == true && IsAdmin;
        }

        /// <summary>
        /// 登出
        /// </summary>
        public void Logout()
        {
            if (!IsAdmin) return;

            IsAdmin = false;
            StopIdleTimer();
            log.Info("管理员已登出，恢复产线模式");
        }

        /// <summary>
        /// 修改管理员密码
        /// </summary>
        public bool ChangePassword(string oldPassword, string newPassword)
        {
            if (!HasAdminAccess) return false;

            bool result = _config.ChangePassword(oldPassword, newPassword);
            if (result)
                log.Info("管理员密码已修改");
            else
                log.Warn("管理员密码未修改。");
            return result;
        }

        /// <summary>
        /// 重置空闲计时器（用户交互时调用）
        /// </summary>
        public void ResetIdleTimer()
        {
            if (!IsPermissionControlEnabled || !IsAdmin) return;

            if (_idleTimer != null)
            {
                _idleTimer.Stop();
                var timeout = GetTimeout();
                if (timeout > TimeSpan.Zero)
                {
                    _idleTimer.Interval = timeout;
                    _idleTimer.Start();
                }
            }
        }

        /// <summary>
        /// 获取当前超时配置（分钟）
        /// </summary>
        public int IdleTimeoutMinutes
        {
            get => _config.IdleTimeoutMinutes;
            set
            {
                if (!_config.TrySetIdleTimeout(value)) return;
                if (IsAdmin)
                {
                    RestartIdleTimer();
                }
            }
        }

        private TimeSpan GetTimeout()
        {
            int minutes = _config.IdleTimeoutMinutes;
            return minutes > 0 ? TimeSpan.FromMinutes(minutes) : TimeSpan.Zero;
        }

        private void StartIdleTimer()
        {
            StopIdleTimer();

            var timeout = GetTimeout();
            if (timeout <= TimeSpan.Zero) return;

            _idleTimer = new DispatcherTimer
            {
                Interval = timeout
            };
            _idleTimer.Tick += IdleTimer_Tick;
            _idleTimer.Start();
        }

        private void StopIdleTimer()
        {
            if (_idleTimer != null)
            {
                _idleTimer.Tick -= IdleTimer_Tick;
                _idleTimer.Stop();
                _idleTimer = null;
            }
        }

        private void RestartIdleTimer()
        {
            if (IsAdmin)
            {
                StartIdleTimer();
                ResetIdleTimer();
            }
        }

        private void IdleTimer_Tick(object? sender, EventArgs e)
        {
            log.Info($"空闲超时（{_config.IdleTimeoutMinutes}分钟），自动登出");
            Logout();
            AutoLoggedOut?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// 释放资源
        /// </summary>
        public void Dispose()
        {
            StopIdleTimer();
            IsAdmin = false;
        }
    }
}
