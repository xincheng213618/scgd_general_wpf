using ColorVision.Common.MVVM;
using ColorVision.Solution;
using ColorVision.UI.HotKey;
using ColorVision.UI.Menus;
using ColorVision.UI.Menus.Base;
using ColorVision.UI.Menus.Base.File;
using ColorVision.UI.Search;
using System.Windows.Input;

namespace ColorVision.UI.Tests;

public sealed class SearchMenuPresentationTests
{
    [Theory]
    [InlineData("文件(_F)...", "文件")]
    [InlineData("项目/解决方案（P）…", "项目/解决方案")]
    [InlineData("Project/Solution (P)...", "Project/Solution")]
    [InlineData("選項(_O）", "選項")]
    [InlineData("_Open A__B…", "Open A_B")]
    public void AccessKeysAndDialogEllipsesAreNotPartOfTheTitle(string header, string expected)
        => Assert.Equal(expected, SearchResultItem.CleanTitle(header));

    [Fact]
    public void FileActionsUseDescriptiveNamesAndKeepTheirMenuPathAndActionIdentity()
    {
        WpfTestHost.Invoke(() =>
        {
            var file = new MenuFile();
            var open = new MenuOpen();
            var solution = new MenuOpenSolution();
            var results = MenuSearchProvider.CreateItems([new MenuFileOpen(), solution, open, file], item => item.OwnerGuid)
                .Select(item => new SearchResultItem(item, "Menus")).ToArray();

            Assert.Equal(2, results.Length);
            Assert.Equal(FileHotkeyText.OpenFile, results[0].Title);
            Assert.Equal(typeof(MenuFileOpen).FullName, results[0].ActionId);
            Assert.Same(solution.Command, results[1].Source.Command);
            Assert.Contains(SearchResultItem.CleanTitle(solution.Header), results[1].Aliases);
            Assert.All(results, result =>
            {
                Assert.Equal($"{SearchResultItem.CleanTitle(file.Header)} › {SearchResultItem.CleanTitle(open.Header)}", result.Context);
                Assert.Contains(result.Context, result.Aliases);
            });
        });
    }

    [Fact]
    public void MenuLocationsHonorScopedOverridesAndIgnoreUnrelatedAndCyclicParents()
    {
        var command = new RelayCommand(_ => throw new InvalidOperationException());
        var action = new MenuItemMetadata { Header = "Inspect", GuidId = "Inspect", OwnerGuid = "Tools", Command = command };
        var unrelated = new MenuItemMetadata { Header = "Unrelated", GuidId = "Group", TargetName = "Other" };
        var global = new MenuItemMetadata { Header = "Shared", GuidId = "Group", TargetName = MenuItemConstants.GlobalTarget };
        var group = new MenuItemMetadata { Header = "_Group", GuidId = "Group", OwnerGuid = "Group" };
        SearchMeta result = Assert.Single(MenuSearchProvider.CreateItems([action, unrelated, global, group],
            item => item == action ? "Group" : item.OwnerGuid));
        Assert.Equal("Group", result.Context);
        Assert.Same(command, result.Command);
    }

    [Fact]
    public void EmptyMenuGroupsAreOmittedWithoutDiscardingActionsThatOnlyOverrideTheirCommands()
    {
        WpfTestHost.Invoke(() =>
        {
            Assert.Null(MenuSearchProvider.CreateSearchItem(new MenuOpen()));
            Assert.Same(ApplicationCommands.Print, MenuSearchProvider.CreateSearchItem(new MenuPrint())?.Command);
            var custom = new RelayOnlyMenu();
            Assert.Same(custom.RelayCommand, MenuSearchProvider.CreateSearchItem(custom)?.Command);
        });
    }

    [Fact]
    public void WorkspaceAndSettingNamesRetainLiteralUnderscores()
    {
        const string path = @"C:\Projects\White51_Test";
        var workspace = new MenuItemMetadata
        {
            Header = "_1  White51_Test  [Folder] — " + path, GuidId = path,
            OwnerGuid = "MenuRecentWorkspace", Command = new RelayCommand(_ => { }),
        };
        SearchMeta result = Assert.IsType<SearchMeta>(MenuSearchProvider.CreateSearchItem(workspace));
        Assert.Equal("White51_Test", new SearchResultItem(result, "Menus").Title);
        Assert.Equal(path, result.Description);
        var setting = new SearchMeta { Header = "camera_01", Type = SearchType.Menu, CategoryKey = "Settings" };
        Assert.Equal("camera_01", new SearchResultItem(setting, "Settings").Title);
    }

    private sealed class RelayOnlyMenu : MenuItemBase
    {
        public override string Header => "Inspect";
        public override string OwnerGuid => MenuItemConstants.Tool;
        public override RelayCommand RelayCommand { get; } = new(_ => throw new InvalidOperationException());
    }
}
