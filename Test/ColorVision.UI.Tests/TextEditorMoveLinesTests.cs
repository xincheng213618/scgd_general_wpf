using ColorVision.Solution.Editor.AvalonEditor;
using ICSharpCode.AvalonEdit;

namespace ColorVision.UI.Tests;

public sealed class TextEditorMoveLinesTests
{
    [Theory]
    [InlineData(-1, "\tβ\r\n文🙂\nheader\rlast", "\tβ\r\n文🙂")]
    [InlineData(1, "header\r\nlast\n\tβ\r文🙂", "\tβ\r文🙂")]
    public void MoveSelectionKeepsDestinationLineEndingsAndIsOneUndoStep(int direction,
        string expectedText, string expectedSelection)
    {
        StaTest.Run(() =>
        {
            const string original = "header\r\n\tβ\n文🙂\rlast";
            var editor = new TextEditor { Text = original };
            int start = editor.Document.GetLineByNumber(2).Offset;
            int end = editor.Document.GetLineByNumber(4).Offset;
            editor.Select(start, end - start);
            int changes = 0;
            editor.Document.Changed += (_, _) => changes++;

            EditorTextOperations.MoveLines(editor, direction);

            Assert.Equal(expectedText, editor.Text);
            Assert.Equal(expectedSelection, editor.SelectedText);
            Assert.Equal(1, changes);
            Assert.True(editor.CanUndo);
            editor.Document.UndoStack.Undo();
            Assert.Equal(original, editor.Text);
            Assert.False(editor.CanUndo);
            Assert.True(editor.CanRedo);
            editor.Document.UndoStack.Redo();
            Assert.Equal(expectedText, editor.Text);
        });
    }
}
