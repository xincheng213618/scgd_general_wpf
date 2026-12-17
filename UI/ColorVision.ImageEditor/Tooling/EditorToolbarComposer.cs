using log4net;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;

namespace ColorVision.ImageEditor.Tooling;

/// <summary>Owns only this view's toolbar attachments. Tool instances belong to the factory or content provider.</summary>
internal sealed class EditorToolbarComposer(Func<ToolBarLocal, ToolBar?> resolveToolbar, DrawCanvas canvas)
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(EditorToolbarComposer));
    private readonly Binding _hasImage = new(nameof(DrawCanvas.HasImage)) { Source = canvas, Mode = BindingMode.OneWay };
    private readonly List<Attachment> _attached = [];
    private bool _changingItems;
    private Action? _pending;
    private Dictionary<string, EditorToolPlacement> _layout = new(StringComparer.Ordinal);

    internal bool SetLayout(IReadOnlyDictionary<string, EditorToolPlacement>? layout)
    {
        if (_layout.Count == (layout?.Count ?? 0) &&
            (layout == null || layout.All(pair => _layout.TryGetValue(pair.Key, out var old) && old == pair.Value)))
            return false;

        _layout = layout == null ? new(StringComparer.Ordinal) : new(layout, StringComparer.Ordinal);
        return true;
    }

    private sealed class Placement(EditorToolEntry entry, ToolBar host, ToolBarLocal location, int order,
        EmptyViewBehavior behavior, EditorToolPresenter presenter)
    {
        internal EditorToolEntry Entry { get; } = entry;
        internal ToolBar Host { get; } = host;
        internal ToolBarLocal Location { get; } = location;
        internal int Order { get; } = order;
        internal EmptyViewBehavior Behavior { get; } = behavior;
        internal EditorToolPresenter Presenter { get; } = presenter;
        internal Attachment? Keep { get; set; }

        internal bool Matches(Placement other) =>
            ReferenceEquals(Entry.Tool, other.Entry.Tool) && Entry.SlotId == other.Entry.SlotId &&
            Entry.Descriptor == other.Entry.Descriptor && Host == other.Host && Location == other.Location &&
            Order == other.Order && Behavior == other.Behavior && Presenter.Matches(other.Presenter);
    }

    private sealed class Attachment(Placement placement, FrameworkElement control)
    {
        internal Placement Placement { get; } = placement;
        internal FrameworkElement Control { get; } = control;
        internal Separator? Separator { get; set; }
        internal Thickness? InstalledMargin { get; set; }
        internal EditorToolAvailability? Availability { get; set; }
        internal int StartIndex => Placement.Host.Items.IndexOf(Separator ?? Control);
    }

    internal void Refresh(IReadOnlyList<EditorToolEntry> tools, bool allowReuse, Func<bool> isCurrent)
    {
        if (_changingItems)
        {
            // An Items collection notification cannot safely mutate the same collection on its stack.
            _pending = () => Refresh(tools, allowReuse, isCurrent);
            return;
        }

        List<Placement> plan = new(tools.Count);
        foreach (var entry in tools)
        {
            if (!isCurrent()) return;
            try
            {
                EditorToolPlacement? placement = entry.SlotId != null && _layout.TryGetValue(entry.SlotId, out var value) ? value : null;
                var location = placement?.Location ?? entry.Tool.ToolBarLocal;
                if (!isCurrent()) return;
                if (resolveToolbar(location) is not { } host) continue;
                int order = placement?.Order ?? entry.Tool.Order;
                if (!isCurrent()) return;
                var behavior = entry.Tool.EmptyViewBehavior;
                if (!isCurrent()) return;
                var presenter = EditorToolPresenter.Describe(entry);
                if (placement?.StartsGroup is bool startsGroup) presenter = presenter with { StartsGroup = startsGroup };
                plan.Add(new(entry, host, location, order, behavior, presenter));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.Warn($"Skip toolbar placement from {entry.Tool.GetType().FullName}.", ex);
            }
        }
        if (!isCurrent()) return;

        // LeftTop/Left and RightBottom/Right share real WPF hosts. Order ties keep discovery order.
        var groups = plan.GroupBy(p => p.Host).Select(g => g.OrderBy(p => p.Order).ToArray()).ToArray();
        var keep = new HashSet<Attachment>();
        if (allowReuse)
        {
            foreach (var group in groups) FindReusable(group, keep);
        }

        foreach (var old in _attached.ToArray())
        {
            if (!isCurrent()) return;
            if (!keep.Contains(old)) ChangeItems(() => Detach(old));
        }

        foreach (var group in groups)
        {
            if (!isCurrent()) return;
            var host = group[0].Host;
            int index = group.FirstOrDefault(p => p.Keep != null)?.Keep?.StartIndex ?? host.Items.Count;
            foreach (var item in group)
            {
                if (!isCurrent()) return;
                if (item.Keep != null)
                {
                    index = host.Items.IndexOf(item.Keep.Control) + 1;
                    continue;
                }

                try
                {
                    var control = item.Presenter.Create(item.Entry.Tool);
                    if (!isCurrent())
                    {
                        if (control != null && item.Entry.Tool is not IEditorCustomControlTool)
                            EditorToolPresenter.Release(control);
                        return;
                    }
                    if (control == null || control.Parent != null || VisualTreeHelper.GetParent(control) != null)
                    {
                        Log.Warn($"Skip missing or already attached toolbar control from {item.Entry.Tool.GetType().FullName}.");
                        continue;
                    }
                    var next = new Attachment(item, control);
                    ChangeItems(() => Attach(next, index, isCurrent));
                    if (!isCurrent()) return;
                    index = host.Items.IndexOf(control) + 1;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Log.Warn($"Skip toolbar control from {item.Entry.Tool.GetType().FullName}.", ex);
                }
            }
        }
    }

    private void FindReusable(Placement[] group, HashSet<Attachment> keep)
    {
        int last = -1;
        for (int i = 0; i < group.Length; i++)
        {
            var item = group[i];
            string? slot = item.Entry.SlotId;
            if (string.IsNullOrWhiteSpace(slot) || group.Count(p => p.Entry.SlotId == slot) != 1) continue;
            if (item.Entry.Tool.GetType().Assembly != typeof(ImageView).Assembly && item.Entry.Descriptor?.AllowControlReuse != true)
                continue;

            var old = _attached.Find(a => a.Placement.Matches(item));
            if (old == null || old.Control.Parent != item.Host || old.StartIndex <= last) continue;
            if ((old.Separator != null) != (i > 0 && item.Presenter.StartsGroup)) continue;
            if ((i == 0) != (old.StartIndex == 0)) continue;
            item.Keep = old;
            keep.Add(old);
            last = old.StartIndex;
        }
    }

    private void Attach(Attachment item, int index, Func<bool> isCurrent)
    {
        var placement = item.Placement;
        var control = item.Control;
        _attached.Add(item);
        try
        {
            if (placement.Behavior != EmptyViewBehavior.Enabled)
            {
                item.Availability = new EditorToolAvailability(control, placement.Behavior);
                item.Availability.Attach(_hasImage);
                if (placement.Behavior == EmptyViewBehavior.Hidden) control.Loaded += RemeasureVisibleItem;
            }
            if (!isCurrent()) return;
            if (index > 0 && placement.Presenter.StartsGroup)
            {
                item.Separator = new Separator();
                item.Separator.SetResourceReference(FrameworkElement.StyleProperty, "ImageToolbarSeparator");
                placement.Host.Items.Insert(index++, item.Separator);
            }
            else if (index > 0 && control.ReadLocalValue(FrameworkElement.MarginProperty) == DependencyProperty.UnsetValue)
            {
                item.InstalledMargin = placement.Host.Orientation == Orientation.Vertical
                    ? new Thickness(0, 2, 0, 0) : new Thickness(2, 0, 0, 0);
                control.Margin = item.InstalledMargin.Value;
            }
            if (isCurrent()) placement.Host.Items.Insert(index, control);
        }
        catch
        {
            Detach(item);
            throw;
        }
    }

    private void ChangeItems(Action change)
    {
        _changingItems = true;
        try { change(); }
        finally
        {
            _changingItems = false;
            var pending = _pending;
            _pending = null;
            pending?.Invoke();
        }
    }

    internal void Clear()
    {
        if (_changingItems) { _pending = Clear; return; }
        foreach (var item in _attached.ToArray()) ChangeItems(() => Detach(item));
    }

    private void Detach(Attachment item)
    {
        _attached.Remove(item);
        var control = item.Control;
        var host = item.Placement.Host;
        try
        {
            if (control.Parent == host) host.Items.Remove(control);
            if (item.Separator != null && item.Separator.Parent == host) host.Items.Remove(item.Separator);
            control.Loaded -= RemeasureVisibleItem;
            item.Availability?.Detach();
            if (item.InstalledMargin is { } margin && control.ReadLocalValue(FrameworkElement.MarginProperty) is Thickness current && current == margin)
                control.ClearValue(FrameworkElement.MarginProperty);
            if (item.Placement.Entry.Tool is not IEditorCustomControlTool)
                EditorToolPresenter.Release(control);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Warn($"Failed to detach toolbar control {control.GetType().FullName}.", ex);
        }
    }

    private static void RemeasureVisibleItem(object sender, RoutedEventArgs e)
    {
        // A previously collapsed item can become visible before the first camera frame is laid out.
        if (sender is FrameworkElement { Visibility: Visibility.Visible } item &&
            !ToolBar.GetIsOverflowItem(item) && VisualTreeHelper.GetParent(item) is ToolBarPanel panel &&
            (panel.Orientation == Orientation.Vertical ? item.DesiredSize.Height : item.DesiredSize.Width) == 0)
            panel.InvalidateMeasure();
    }

    internal static Image CreateResourceImage(string resourcePath)
    {
        var image = new Image();
        image.SetResourceReference(Image.SourceProperty, resourcePath);
        return image;
    }
}
