using System;
using System.IO;
using System.Security;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;

namespace ThreeAxisControl
{
    internal partial class AccountSettingsView : UserControl
    {
        private readonly LocalOperatorAccount account;
        private readonly RunLog log;
        private bool accountReady;

        internal AccountSettingsView(LocalOperatorAccount account, RunLog log)
        {
            this.account = account;
            this.log = log;
            InitializeComponent();
        }

        internal Task PendingSave { get; private set; } = Task.CompletedTask;

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (!accountReady && PendingSave.IsCompleted)
                PendingSave = LoadAccountAsync();
        }

        private async Task LoadAccountAsync()
        {
            ShowFeedback("正在读取本机账号…");
            try
            {
                UserNameField.Text = await Task.Run(account.GetUserName);
                accountReady = true;
                Editor.IsEnabled = true;
                ShowFeedback(string.Empty);
            }
            catch (InvalidDataException)
            {
                ShowAccountError("读取本机账号", true);
            }
            catch (Exception ex) when (IsFileAccessError(ex))
            {
                ShowAccountError("读取本机账号");
            }
        }

        private void OnUnloaded(object sender, RoutedEventArgs e) => ClearPasswords();

        private void OnSave(object sender, RoutedEventArgs e)
        {
            if (!accountReady || !PendingSave.IsCompleted)
                return;

            string userName = UserNameField.Text.Trim();
            if (userName.Length == 0)
            {
                ShowFeedback("请输入账号。", true);
                UserNameField.Focus();
                return;
            }

            string currentPassword = CurrentPasswordField.Password;
            if (!ValidateCurrentPassword(currentPassword))
                return;

            string newPassword = NewPasswordField.Password;
            if (newPassword.Length > 0 && (newPassword.Length < 12 || newPassword.Length > 256 || string.IsNullOrWhiteSpace(newPassword)))
            {
                ShowFeedback("新密码须为 12 至 256 个字符，且包含非空白字符。", true);
                NewPasswordField.Focus();
                return;
            }

            if (!string.Equals(newPassword, ConfirmationField.Password, StringComparison.Ordinal))
            {
                ShowFeedback("两次输入的新密码不一致。", true);
                ConfirmationField.Clear();
                ConfirmationField.Focus();
                return;
            }

            PendingSave = SaveAsync(userName, currentPassword, newPassword);
        }

        private async Task SaveAsync(string userName, string currentPassword, string newPassword)
        {
            Editor.IsEnabled = false;
            ClearPasswords();
            ShowFeedback("正在保存账号修改…");
            try
            {
                if (!await Task.Run(() => account.Update(userName, currentPassword, newPassword)))
                {
                    log.Write("修改本机账号失败 · 当前密码不匹配");
                    ShowFeedback("当前密码有误，请重试。", true);
                    return;
                }

                UserNameField.Text = userName;
                log.Write("修改本机账号成功");
                ShowFeedback("账号修改已保存。");
            }
            catch (InvalidDataException)
            {
                ShowAccountError("修改本机账号", true);
            }
            catch (ArgumentException)
            {
                log.Write("修改本机账号失败 · 输入无效");
                ShowFeedback("账号须为 1 至 64 个字符，且不能包含控制字符。请检查输入后重试。", true);
            }
            catch (Exception ex) when (IsFileAccessError(ex))
            {
                ShowAccountError("修改本机账号");
            }
            finally
            {
                Editor.IsEnabled = true;
            }
        }

        private bool ValidateCurrentPassword(string password)
        {
            if (password.Length > 0 && password.Length <= 256)
                return true;

            ShowFeedback(password.Length == 0 ? "请输入当前密码。" : "当前密码有误，请重试。", true);
            CurrentPasswordField.Focus();
            return false;
        }

        private void ShowAccountError(string action, bool invalidData = false)
        {
            log.Write($"{action}失败 · {(invalidData ? "本机账号文件无效" : "本机账号文件不可用")}");
            ShowFeedback(invalidData ? "本机账号文件已损坏，请联系设备管理员。" : "暂时无法访问本机账号，请重试。", true);
        }

        private void ShowFeedback(string message, bool isError = false)
        {
            Feedback.Foreground = (Brush)FindResource(isError ? "AccountError" : "AccountMuted");
            Feedback.Text = message;
            if (UIElementAutomationPeer.FromElement(Feedback) is AutomationPeer peer)
                peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }

        private void ClearPasswords()
        {
            CurrentPasswordField.Clear();
            NewPasswordField.Clear();
            ConfirmationField.Clear();
        }

        private static bool IsFileAccessError(Exception exception) =>
            exception is IOException || exception is UnauthorizedAccessException || exception is SecurityException;
    }
}
