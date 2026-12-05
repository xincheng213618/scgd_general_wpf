using ICSharpCode.AvalonEdit.Document;
using System.Globalization;
using System.IO;
using System.Text;
using AvalonTextEditor = ICSharpCode.AvalonEdit.TextEditor;

namespace ColorVision.Solution.Editor.AvalonEditor;

internal static class EditorTextOperations
{
    internal static string? CommentPrefix(string? language) => language switch
    {
        "Python" or "PowerShell" or "Boo" or "Ruby" or "YAML" => "#",
        "C#" or "C++" or "Java" or "JavaScript" or "PHP" => "//",
        "SQL" or "TSQL" => "--",
        _ => null
    };

    internal static (DocumentLine First, DocumentLine Last) SelectedLines(AvalonTextEditor editor)
    {
        var first = editor.Document.GetLineByOffset(editor.SelectionStart);
        int end = editor.SelectionStart + editor.SelectionLength;
        var last = editor.Document.GetLineByOffset(end);
        if (editor.SelectionLength > 0 && last.Offset == end && last.PreviousLine != null) last = last.PreviousLine;
        return (first, last);
    }

    internal static void ToggleComment(AvalonTextEditor editor, string prefix)
    {
        if (editor.IsReadOnly) return;
        var (first, last) = SelectedLines(editor);
        int firstNumber = first.LineNumber, lastNumber = last.LineNumber;
        var lines = Enumerable.Range(firstNumber, lastNumber - firstNumber + 1).Select(editor.Document.GetLineByNumber)
            .Select(line => (Line: line, Text: editor.Document.GetText(line))).Where(x => !string.IsNullOrWhiteSpace(x.Text)).ToArray();
        if (lines.Length == 0) return;
        bool uncomment = lines.All(x => x.Text.TrimStart().StartsWith(prefix, StringComparison.Ordinal));
        using (editor.Document.RunUpdate())
        {
            foreach (var (line, text) in lines.Reverse())
            {
                int indent = text.Length - text.TrimStart().Length;
                if (uncomment)
                {
                    int length = prefix.Length;
                    if (text.Length > indent + length && text[indent + length] == ' ') length++;
                    editor.Document.Remove(line.Offset + indent, length);
                }
                else editor.Document.Insert(line.Offset + indent, prefix + " ");
            }
        }
        var startLine = editor.Document.GetLineByNumber(firstNumber);
        var endLine = editor.Document.GetLineByNumber(lastNumber);
        editor.Select(startLine.Offset, endLine.EndOffset - startLine.Offset);
    }

    internal static void Duplicate(AvalonTextEditor editor)
    {
        if (editor.IsReadOnly) return;
        if (editor.SelectionLength > 0)
        {
            string text = editor.SelectedText;
            int end = editor.SelectionStart + editor.SelectionLength;
            editor.Document.Insert(end, text);
            editor.Select(end, text.Length);
        }
        else
        {
            var line = editor.Document.GetLineByOffset(editor.CaretOffset);
            string newline = NewLine(editor.Document);
            int column = editor.CaretOffset - line.Offset;
            string text = editor.Document.GetText(line);
            int offset = line.EndOffset;
            editor.Document.Insert(offset, newline + text);
            editor.CaretOffset = offset + newline.Length + column;
        }
        editor.TextArea.Caret.BringCaretToView();
    }

    internal static void MoveLines(AvalonTextEditor editor, int direction)
    {
        if (editor.IsReadOnly) return;
        var (first, last) = SelectedLines(editor);
        var neighbor = direction < 0 ? first.PreviousLine : last.NextLine;
        if (neighbor == null) return;
        int caretColumn = editor.TextArea.Caret.Column;
        bool selected = editor.SelectionLength > 0;
        int firstNumber = first.LineNumber;
        int count = last.LineNumber - firstNumber + 1;
        var rangeFirst = direction < 0 ? neighbor : first;
        var rangeLast = direction < 0 ? last : neighbor;
        var document = editor.Document;
        int offset = rangeFirst.Offset;
        int length = rangeLast.Offset + rangeLast.TotalLength - offset;
        var replacement = new StringBuilder(length);
        using var writer = new StringWriter(replacement, CultureInfo.InvariantCulture);
        var source = direction < 0 ? rangeFirst.NextLine! : rangeLast;
        // Rotate the contents while keeping the delimiter at each destination line.
        for (var destination = rangeFirst; ; destination = destination.NextLine!)
        {
            document.WriteTextTo(writer, source.Offset, source.Length);
            if (destination.DelimiterLength > 0)
                document.WriteTextTo(writer, destination.EndOffset, destination.DelimiterLength);
            if (destination == rangeLast)
                break;
            source = source == rangeLast ? rangeFirst : source.NextLine!;
        }
        document.Replace(offset, length, replacement.ToString());
        var newFirst = editor.Document.GetLineByNumber(firstNumber + direction);
        var newLast = editor.Document.GetLineByNumber(firstNumber + direction + count - 1);
        if (selected) editor.Select(newFirst.Offset, newLast.EndOffset - newFirst.Offset);
        else editor.CaretOffset = newFirst.Offset + Math.Min(caretColumn - 1, newFirst.Length);
        editor.TextArea.Caret.BringCaretToView();
    }

    internal static string NewLine(TextDocument document)
    {
        foreach (var line in document.Lines)
            if (line.DelimiterLength > 0) return document.GetText(line.EndOffset, line.DelimiterLength);
        return Environment.NewLine;
    }
}
