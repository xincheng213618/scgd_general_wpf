using ColorVision.UI.HotKey;
using System.Windows.Input;

namespace ColorVision.UI.Tests;

public sealed class HotkeySettingsViewModelTests
{
    [Fact]
    public void SearchMatchesChordFormattingAcrossFieldsAndKeepsCategoryFilters()
    {
        var save = new HotKeys
        {
            Id = "command.save",
            DisplayName = "Save",
            Description = "Camera snapshot",
            Hotkey = new(Key.S, ModifierKeys.Control),
            DefaultHotkey = new(Key.S, ModifierKeys.Control),
        };
        var unassigned = new HotKeys
        {
            Id = "command.open",
            DisplayName = "Open",
            Description = "Camera workspace",
            DefaultHotkey = new(Key.O, ModifierKeys.Control),
        };
        var viewModel = new HotkeySettingsViewModel(() => [save, unassigned], () => [], _ => throw new InvalidOperationException());

        viewModel.Search = "ctrl\u2003+\ts CAMERA";
        Assert.Same(save, Assert.Single(viewModel.Rows).Value);
        viewModel.FilterIndex = 1;
        Assert.Empty(viewModel.Rows);

        viewModel.Search = " + \u3000+ ";
        Assert.Same(unassigned, Assert.Single(viewModel.Rows).Value);
        viewModel.FilterIndex = 2;
        viewModel.Search = HotkeyEditorText.Modified;
        Assert.Same(unassigned, Assert.Single(viewModel.Rows).Value);

        viewModel.ClearFilters();
        Assert.Equal([save, unassigned], viewModel.Rows.Select(row => row.Value));
    }
}
