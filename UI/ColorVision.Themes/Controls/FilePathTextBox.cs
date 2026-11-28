using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;

namespace ColorVision.Themes.Controls;

public sealed class FilePathTextBox : HandyControl.Controls.TextBox
{
    private FrameworkElement? contentHost;
    private AdornerLayer? previewLayer;
    private PathPreview? preview;

    public FilePathTextBox()
    {
        SetBinding(ToolTipProperty, new Binding(nameof(Text)) { Source = this });
        ToolTipOpening += (_, e) =>
        {
            if (string.IsNullOrEmpty(Text)) e.Handled = true;
        };
        Loaded += (_, _) => AttachPreview();
        Unloaded += (_, _) => DetachPreview();
        IsKeyboardFocusWithinChanged += (_, _) => UpdatePreview();
        IsVisibleChanged += (_, _) => UpdatePreview();
    }

    public override void OnApplyTemplate()
    {
        DetachPreview();
        base.OnApplyTemplate();
        contentHost = GetTemplateChild("PART_ContentHost") as FrameworkElement;
        if (IsLoaded) AttachPreview();
    }

    protected override Size MeasureOverride(Size constraint)
    {
        Size desired = base.MeasureOverride(constraint);
        return double.IsFinite(MaxWidth) && double.IsFinite(constraint.Width)
            ? new Size(constraint.Width, desired.Height)
            : desired;
    }

    protected override void OnTextChanged(TextChangedEventArgs e)
    {
        base.OnTextChanged(e);
        UpdatePreview();
    }

    private void AttachPreview()
    {
        if (preview != null || contentHost == null) return;

        previewLayer = AdornerLayer.GetAdornerLayer(contentHost);
        if (previewLayer == null) return;

        preview = new PathPreview(contentHost, this) { IsClipEnabled = true };
        previewLayer.Add(preview);
        UpdatePreview();
    }

    private void DetachPreview()
    {
        if (preview == null) return;

        contentHost!.SetCurrentValue(OpacityProperty, 1d);
        previewLayer!.Remove(preview);
        preview = null;
        previewLayer = null;
    }

    private void UpdatePreview()
    {
        if (preview == null || contentHost == null) return;

        bool showPreview = IsVisible && !IsKeyboardFocusWithin && !string.IsNullOrEmpty(Text);
        if (showPreview)
        {
            string fileName = Path.GetFileName(Text);
            preview.Caption.Text = string.IsNullOrEmpty(fileName) ? Text : fileName;
        }

        // The native TextBox keeps its full text, selection, binding and input behavior.
        preview.Visibility = showPreview ? Visibility.Visible : Visibility.Collapsed;
        contentHost.SetCurrentValue(OpacityProperty, showPreview ? 0d : 1d);
    }

    private sealed class PathPreview : Adorner
    {
        public MiddleEllipsisText Caption { get; } = new() { VerticalAlignment = VerticalAlignment.Center };

        public PathPreview(FrameworkElement contentHost, FilePathTextBox owner) : base(contentHost)
        {
            IsHitTestVisible = false;
            foreach (DependencyProperty property in new[] { FontFamilyProperty, FontSizeProperty, FontStyleProperty, FontWeightProperty, FontStretchProperty, ForegroundProperty })
            {
                Caption.SetBinding(property, new Binding(property.Name) { Source = owner });
            }
            if (contentHost is Control control)
                Caption.SetBinding(MarginProperty, new Binding(nameof(Padding)) { Source = control });
            AddVisualChild(Caption);
        }

        protected override int VisualChildrenCount => 1;

        protected override Visual GetVisualChild(int index) => Caption;

        protected override Size MeasureOverride(Size constraint)
        {
            Size size = AdornedElement.RenderSize;
            Caption.Measure(size);
            return size;
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            Caption.Arrange(new Rect(finalSize));
            return finalSize;
        }
    }
}
