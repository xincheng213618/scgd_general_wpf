using System;
using System.ComponentModel;
using System.IO;
using System.Security;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Media;

namespace ThreeAxisControl
{
    internal partial class LoginWindow : Window
    {
        private readonly LocalOperatorAccount account;
        private readonly RunLog log;
        private readonly bool setupRequired;
        private bool submitting;

        internal LoginWindow(LocalOperatorAccount account, RunLog log, bool setupRequired)
        {
            this.account = account;
            this.log = log;
            this.setupRequired = setupRequired;
            InitializeComponent();

            if (setupRequired)
            {
                FormTitle.Text = "创建本机操作员账号";
                Confirmation.Visibility = Visibility.Visible;
                Submit.Content = "创建并登录";
            }

            Loaded += (_, __) => UserNameField.Focus();
        }

        private async void OnSubmit(object sender, RoutedEventArgs e)
        {
            if (submitting)
                return;

            string userName = UserNameField.Text.Trim();
            if (userName.Length == 0)
            {
                ShowFeedback("请输入账号。", true);
                UserNameField.Focus();
                return;
            }

            string password = PasswordField.Password;
            if (password.Length == 0 || (setupRequired && (password.Length < 12 || password.Length > 256)))
            {
                ShowFeedback(setupRequired ? "请输入 12 至 256 个字符的密码。" : "请输入密码。", true);
                PasswordField.Focus();
                return;
            }

            if (setupRequired && !string.Equals(password, ConfirmField.Password, StringComparison.Ordinal))
            {
                ShowFeedback("两次输入的密码不一致。", true);
                ConfirmField.Clear();
                ConfirmField.Focus();
                return;
            }

            submitting = true;
            Fields.IsEnabled = false;
            Actions.IsEnabled = false;
            PasswordField.Clear();
            ConfirmField.Clear();
            ShowFeedback(setupRequired ? "正在创建账号…" : "正在验证账号…", false);

            bool accepted;
            try
            {
                if (setupRequired)
                {
                    await Task.Run(() => account.Create(userName, password));
                    accepted = true;
                }
                else
                {
                    accepted = await Task.Run(() => account.Verify(userName, password));
                }
            }
            catch (ArgumentException) when (setupRequired)
            {
                log.Write("创建本机操作员账号失败 · 输入无效");
                ShowFeedback("账号最多 64 个字符，密码须包含非空白字符。", true);
                return;
            }
            catch (InvalidDataException)
            {
                log.Write("登录失败 · 本机账号文件无效");
                ShowFeedback("本机账号文件已损坏，请联系设备管理员。", true);
                return;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SecurityException)
            {
                log.Write("登录失败 · 本机账号文件不可用");
                ShowFeedback("暂时无法访问本机账号，请重试。", true);
                return;
            }
            finally
            {
                submitting = false;
                Fields.IsEnabled = true;
                Actions.IsEnabled = true;
                PasswordField.Focus();
            }

            if (!accepted)
            {
                log.Write("登录失败 · 账号或密码不匹配");
                ShowFeedback("账号或密码有误，请重试。", true);
                return;
            }

            log.Write(setupRequired ? "已创建本机操作员账号并登录" : "操作员登录成功");
            DialogResult = true;
        }

        private void ShowFeedback(string message, bool isError)
        {
            Feedback.Foreground = (Brush)FindResource(isError ? "Error" : "Muted");
            Feedback.Text = message;
            if (UIElementAutomationPeer.FromElement(Feedback) is AutomationPeer peer)
                peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            base.OnClosing(e);
            if (submitting)
                e.Cancel = true;
        }

        protected override void OnClosed(EventArgs e)
        {
            PasswordField.Clear();
            ConfirmField.Clear();
            if (DialogResult != true)
                log.Write("操作员取消登录");

            base.OnClosed(e);
        }
    }
}
