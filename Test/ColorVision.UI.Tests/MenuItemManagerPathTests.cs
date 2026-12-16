using ColorVision.UI.Desktop.MenuItemManager;
using ColorVision.UI.Menus;
using System.Collections.ObjectModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows.Controls;

namespace ColorVision.UI.Tests;

public sealed class MenuItemManagerPathTests
{
    private const string LocalTarget = "Menu Path Test";
    private const string OtherTarget = "Other Surface";

    [Fact]
    public void OwnerPathsKeepTargetPrecedenceAndExistingFallbacks()
    {
        StaTest.Run(() =>
        {
            MenuItemManagerWindow editor = CreateEditor(
                Item(LocalTarget, "parent", "Local First"),
                Item(LocalTarget, "parent", "Local Later"),
                Item(MenuItemConstants.GlobalTarget, "parent", "Global Parent"),
                Item(OtherTarget, "parent", "Other Parent"),
                Item(LocalTarget, "child", "Local Child", "parent"),
                Item(MenuItemConstants.GlobalTarget, "child", "Global Child", "parent"),
                Item(LocalTarget, "orphan", "Orphan", "missing"),
                Item(LocalTarget, "cycle-a", "Cycle A", "cycle-b"),
                Item(LocalTarget, "cycle-b", "Cycle B", "cycle-a"));

            Invoke(editor, "BuildAvailableOwnerGuids");

            Assert.Equal($"[{LocalTarget}] Menu > Local First > Local Child", PathFor(editor, LocalTarget, "child"));
            Assert.Equal($"[{MenuItemConstants.GlobalTarget}] Menu > Global Parent > Global Child",
                PathFor(editor, MenuItemConstants.GlobalTarget, "child"));
            Assert.Equal($"[{LocalTarget}] missing > Orphan", PathFor(editor, LocalTarget, "orphan"));
            Assert.Equal($"[{LocalTarget}] cycle-b > Cycle A > Cycle B > Cycle A", PathFor(editor, LocalTarget, "cycle-a"));
            Assert.DoesNotContain(editor.AvailableOwnerGuids, option => option.TargetName == OtherTarget);
        });
    }

    [Fact]
    public void SearchRefreshUsesTheEditedOwnerAndRestoresTheVisibleSelection()
    {
        // ShowDetail creates a ComboBox that inherits styles from the shared WPF application.
        WpfTestHost.Invoke(() =>
        {
            MenuItemSetting leaf = Item(LocalTarget, "leaf", "Action", "local");
            MenuItemManagerWindow editor = CreateEditor(
                Item(LocalTarget, "local", "Local Folder"),
                Item(MenuItemConstants.GlobalTarget, "shared", "Shared Folder"),
                leaf);
            var search = (TextBox)Activator.CreateInstance(Field("SearchBox").FieldType)!;
            search.Text = "shared";
            var grid = new DataGrid();
            var title = new TextBlock();
            Set(editor, "SearchBox", search);
            Set(editor, "MenuItemDataGrid", grid);
            Set(editor, "ListTitle", title);
            Set(editor, "_selectedSetting", leaf);

            Invoke(editor, "RefreshMenuItemList");

            Assert.Equal("Search Results (1)", title.Text);
            Assert.Null(grid.SelectedItem);

            leaf.OwnerGuidOverride = "shared";
            Invoke(editor, "RefreshMenuItemList");

            Assert.Equal("Search Results (2)", title.Text);
            var row = Assert.IsType<MenuItemListRow>(grid.SelectedItem);
            Assert.Same(leaf, row.Setting);
            Assert.Equal("Menu > Shared Folder > Action", row.CurrentPath);

            var detailPanel = new StackPanel();
            Set(editor, "DetailTitle", new TextBlock());
            Set(editor, "DetailPanel", detailPanel);
            Invoke(editor, "BuildAvailableOwnerGuids");
            Invoke(editor, "ShowDetail", leaf);

            string[] values = detailPanel.Children.OfType<Grid>().Take(5)
                .Select(info => ((TextBlock)info.Children[1]).Text).ToArray();
            Assert.Equal(
                ["Menu > Shared Folder > Action", LocalTarget, "leaf", "Menu > Local Folder", "Menu > Shared Folder"],
                values);
        });
    }

    private static MenuItemManagerWindow CreateEditor(params MenuItemSetting[] settings)
    {
        // Seed the window's editing draft without loading or persisting workstation settings.
        var editor = (MenuItemManagerWindow)RuntimeHelpers.GetUninitializedObject(typeof(MenuItemManagerWindow));
        Set(editor, "_allSettings", new ObservableCollection<MenuItemSetting>(settings));
        Set(editor, "_selectedTargetName", LocalTarget);
        return editor;
    }

    private static MenuItemSetting Item(string target, string key, string label, string? owner = null) =>
        new() { TargetName = target, GuidId = key, Header = label, OwnerGuid = owner };

    private static string PathFor(MenuItemManagerWindow editor, string target, string key) =>
        Assert.Single(editor.AvailableOwnerGuids, option => option.ScopeKey == new MenuItemScopeKey(target, key)).DisplayPath;

    private static FieldInfo Field(string name) =>
        typeof(MenuItemManagerWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static void Set(MenuItemManagerWindow editor, string name, object value) => Field(name).SetValue(editor, value);

    private static void Invoke(MenuItemManagerWindow editor, string name, params object[] arguments) =>
        typeof(MenuItemManagerWindow).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor, arguments);
}
