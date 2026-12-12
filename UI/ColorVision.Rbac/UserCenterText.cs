using ColorVision.Solution.Properties;
using ColorVision.UI.Authorizations;
using System.Globalization;

namespace ColorVision.Rbac
{
    public static class UserCenterText
    {
        public static string Profile => Get(nameof(Profile));
        public static string Description => Get(nameof(Description));
        public static string CurrentSession => Get(nameof(CurrentSession));
        public static string TotalRuntime => Get(nameof(TotalRuntime));
        public static string LaunchCount => Get(nameof(LaunchCount));
        public static string TotalFlowCount => Get(nameof(TotalFlowCount));
        public static string Last7CompletionRate => Get(nameof(Last7CompletionRate));
        public static string FlowActivity => Get(nameof(FlowActivity));
        public static string RefreshStatistics => Get(nameof(RefreshStatistics));
        public static string AccountOverview => Get(nameof(AccountOverview));
        public static string AccountUpdated => Get(nameof(AccountUpdated));
        public static string FirstUsage => Get(nameof(FirstUsage));
        public static string FlowInsights => Get(nameof(FlowInsights));
        public static string Last7Executions => Get(nameof(Last7Executions));
        public static string AverageFlowDuration => Get(nameof(AverageFlowDuration));
        public static string ActiveDays => Get(nameof(ActiveDays));
        public static string BusiestDay => Get(nameof(BusiestDay));
        public static string LastLaunch => Get(nameof(LastLaunch));
        public static string ActivityLess => Get(nameof(ActivityLess));
        public static string ActivityMore => Get(nameof(ActivityMore));

        internal static string GetPermissionModeName(PermissionMode mode) => mode switch
        {
            PermissionMode.SuperAdministrator => DisplayText.Get("超级管理员"),
            PermissionMode.Administrator => DisplayText.Get("管理员"),
            PermissionMode.PowerUser => DisplayText.Get("高级用户"),
            PermissionMode.User => DisplayText.Get("普通用户"),
            PermissionMode.Guest => DisplayText.Get("访客"),
            _ => "--"
        };

        private static string Get(string name) =>
            Resources.ResourceManager.GetString("Sol_UserCenter_" + name, CultureInfo.CurrentUICulture) ?? name;
    }
}
