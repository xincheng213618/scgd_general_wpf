using ColorVision.Common.ThirdPartyApps;
using ColorVision.Engine.Messages;
using ColorVision.ToolPlugins.HostBenchmark;
using ColorVision.UI.Authorizations;
using ColorVision.UI.Desktop.MenuItemManager;
using ColorVision.UI.Desktop.ThirdPartyApps;
using ColorVision.UI.Menus;
using ColorVision.UI.Menus.Base.Edit;
using ColorVision.UI.Menus.Base.File;
using ColorVision.UI.Search;

namespace ColorVision.UI.Tests
{
    [CollectionDefinition(CollectionName, DisableParallelization = true)]
    public sealed class AuthorizationStateTestGroup
    {
        public const string CollectionName = "Authorization state";
    }

    [Collection(AuthorizationStateTestGroup.CollectionName)]
    public sealed class ThirdPartyAppInfoTests
    {
        [Fact]
        public void DefaultsKeepExistingProvidersExternalAndAvailableToGuests()
        {
            var app = new ThirdPartyAppInfo();

            Assert.Equal(ThirdPartyAppCategory.External, app.Category);
            Assert.Equal(PermissionMode.Guest, app.RequiredPermission);
            Assert.True(app.IsAuthorizedFor(PermissionMode.Guest));
        }

        [Theory]
        [InlineData(PermissionMode.SuperAdministrator, true)]
        [InlineData(PermissionMode.Administrator, true)]
        [InlineData(PermissionMode.PowerUser, false)]
        [InlineData(PermissionMode.User, false)]
        [InlineData(PermissionMode.Guest, false)]
        public void AdministratorToolUsesExistingPermissionHierarchy(PermissionMode currentPermission, bool expected)
        {
            var app = new ThirdPartyAppInfo
            {
                Category = ThirdPartyAppCategory.Internal,
                RequiredPermission = PermissionMode.Administrator,
            };

            Assert.Equal(expected, app.IsAuthorizedFor(currentPermission));
        }

        [Fact]
        public void DirectCommandExecutionCannotBypassRequiredPermission()
        {
            Authorization previousAuthorization = Authorization.Instance;
            try
            {
                var authorization = new Authorization { PermissionMode = PermissionMode.User };
                Authorization.Instance = authorization;
                bool launched = false;
                var app = new ThirdPartyAppInfo
                {
                    RequiredPermission = PermissionMode.Administrator,
                    LaunchAction = () => launched = true,
                };

                app.DoubleClickCommand.Execute(null);
                Assert.False(launched);

                authorization.PermissionMode = PermissionMode.Administrator;
                app.DoubleClickCommand.Execute(null);
                Assert.True(launched);
            }
            finally
            {
                Authorization.Instance = previousAuthorization;
            }
        }

        [Fact]
        public void ServiceManagerHelpMenuIsAvailableToGuests()
        {
            Authorization previousAuthorization = Authorization.Instance;
            try
            {
                var authorization = new Authorization { PermissionMode = PermissionMode.Guest };
                Authorization.Instance = authorization;
                var menu = new WindowsServicePlugin.ServiceManager.MenuServiceManager();

                Assert.Equal(MenuItemConstants.Help, menu.OwnerGuid);
                Assert.Equal("ServiceManager", menu.GuidId);
                Assert.Equal(0, menu.Order);
                Assert.True(menu.Command!.CanExecute(null));
            }
            finally
            {
                Authorization.Instance = previousAuthorization;
            }
        }

        [Fact]
        public void MessageRecordsToolIsAvailableToGuestsUnderItsWindowAndFormerMenuNames()
        {
            Authorization previousAuthorization = Authorization.Instance;
            try
            {
                Authorization.Instance = new Authorization { PermissionMode = PermissionMode.Guest };
                var app = Assert.Single(new MessagesListAppProvider().GetThirdPartyApps());
                app.RefreshStatus();

                Assert.Equal(ThirdPartyAppCategory.Internal, app.Category);
                Assert.NotNull(app.LaunchAction);
                var search = Assert.Single(ThirdPartyAppSearchProvider.CreateItems([app]));
                var result = new SearchResultItem(search, "Tools");
                Assert.True(search.Command!.CanExecute(null));
                Assert.Same(result, Assert.Single(SearchQuery.MatchAndRank([result], [], Engine.Properties.Resources.MsgLogWindow)));
                Assert.Same(result, Assert.Single(SearchQuery.MatchAndRank([result], [], Engine.Properties.Resources.MsgLogWin)));
            }
            finally
            {
                Authorization.Instance = previousAuthorization;
            }
        }

        [Fact]
        public void NetworkConnectionsIsTheOnlyBuiltInSystemTool()
        {
            var app = Assert.Single(new SystemAppProvider().GetThirdPartyApps());

            Assert.Equal(ThirdPartyAppCategory.System, app.Category);
            Assert.Equal("control.exe", app.LaunchPath);
            Assert.Equal("ncpa.cpl", app.LaunchArguments);
        }

        [Fact]
        public void BenchmarkIsAnInternalToolAvailableToGuests()
        {
            var app = Assert.Single(new HostBenchmarkAppProvider().GetThirdPartyApps());

            Assert.Equal(ThirdPartyAppCategory.Internal, app.Category);
            Assert.True(app.IsAuthorizedFor(PermissionMode.Guest));
            Assert.NotNull(app.LaunchAction);
        }

        [Fact]
        public void PrintAndCutHaveDistinctMenuIdentities()
        {
            Assert.NotEqual(new MenuCut().GuidId, new MenuPrint().GuidId);
        }
    }
}
