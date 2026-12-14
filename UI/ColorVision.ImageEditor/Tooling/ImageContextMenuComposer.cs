using ColorVision.Algorithms;
using ColorVision.ImageEditor.Abstractions;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.Draw.Special;
using ColorVision.ImageEditor.Properties;
using ColorVision.UI.Menus;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ColorVision.ImageEditor.Tooling
{
    /// <summary>Composes context menus from the active drawing and extension contributions.</summary>
    internal sealed class ImageContextMenuComposer(EditorContext context)
    {
        private readonly EditorContext _context = context;

        internal void HandleOpening(object sender, ContextMenuEventArgs e)
        {
            _context.ContextMenu.Items.Clear();
            bool hasImage = _context.DrawCanvas.HasImage;
            if (hasImage && !TryCreateReferenceLineContextMenu() && _context.IsImageEditMode)
            {
                Point mouseDownPoint = Mouse.GetPosition(_context.DrawCanvas);
                Visual? mouseVisual = _context.DrawCanvas.GetVisual<Visual>(mouseDownPoint);
                if (mouseVisual is SelectEditorVisual selectEditorVisual && selectEditorVisual.GetVisual(mouseDownPoint) is ISelectVisual selectVisual)
                {
                    AddDrawingItems(selectVisual, selectEditorVisual);
                }
                else if (mouseVisual != null)
                {
                    AddDrawingItems(mouseVisual);
                }
            }

            if (_context.ContextMenu.HasItems)
            {
                AddMetadataItems(ContentMenuProvider?.GetContextMenuItems() ?? []);
            }
            else
            {
                AddMetadataItems(GetStandardItems(hasImage));
            }

            e.Handled = _context.ContextMenu.Items.Count == 0;
        }

        internal void AddDrawingItems(object drawing, SelectEditorVisual? selection = null)
        {
            var analysis = new Dictionary<AlgorithmInteractiveGroupPresentation, List<MenuItem>>();
            AddFor(drawing);
            if (selection != null) AddFor(selection);
            if (analysis.Count == 0) return;

            MenuItem measurements = new() { Header = Resources.Algorithm_AlgorithmCalls };
            foreach (var (group, items) in analysis.OrderBy(entry => entry.Key.Order))
            {
                ItemCollection destination = measurements.Items;
                if (analysis.Count > 1)
                {
                    string? header = group.ResourceKey != null ? Resources.ResourceManager.GetString(group.ResourceKey, Resources.Culture) : null;
                    MenuItem category = new() { Header = header ?? group.DisplayName };
                    measurements.Items.Add(category);
                    destination = category.Items;
                }
                foreach (MenuItem item in items) destination.Add(item);
            }

            if (_context.ContextMenu.HasItems) _context.ContextMenu.Items.Add(new Separator());
            _context.ContextMenu.Items.Add(measurements);

            void AddFor(object target)
            {
                var providers = _context.IEditorToolFactory.ContextMenuProviders
                    .Where(provider => provider.ContextType.IsInstanceOfType(target))
                    .OrderBy(provider => provider is not DrawingVisualBaseDVContextMenu);
                foreach (var provider in providers)
                {
                    var group = provider.AnalysisGroup;
                    foreach (MenuItem item in provider.GetContextMenuItems(target))
                    {
                        if (item.Visibility != Visibility.Visible) continue;
                        if (group == null)
                        {
                            _context.ContextMenu.Items.Add(item);
                            continue;
                        }
                        if (!analysis.TryGetValue(group, out var items))
                        {
                            items = new List<MenuItem>();
                            analysis.Add(group, items);
                        }
                        items.Add(item);
                    }
                }
            }
        }

        private bool TryCreateReferenceLineContextMenu()
        {
            ToolReferenceLine? referenceTool = _context.IEditorToolFactory.GetIEditorTool<ToolReferenceLine>();
            if (referenceTool?.IsChecked != true)
            {
                return false;
            }

            ReferenceLine referenceLine = referenceTool.ReferenceLine;
            foreach (var provider in _context.IEditorToolFactory.ContextMenuProviders)
            {
                if (!provider.ContextType.IsAssignableFrom(referenceLine.GetType()))
                {
                    continue;
                }

                foreach (var item in provider.GetContextMenuItems(referenceLine))
                {
                    _context.ContextMenu.Items.Add(item);
                }
            }

            return _context.ContextMenu.Items.Count > 0;
        }

        private IIEditorToolContextMenu? ContentMenuProvider =>
            (_context.ImageView.ImageContentCapability ?? (object?)_context.IImageOpen) as IIEditorToolContextMenu;

        private List<MenuItemMetadata> GetStandardItems(bool hasImage, Dictionary<MenuItemMetadata, IIEditorToolContextMenu>? providers = null)
        {
            List<MenuItemMetadata> metadata = [];
            if (hasImage && ContentMenuProvider is { } content) Add(content, content.GetContextMenuItems());
            foreach (var provider in _context.IEditorToolFactory.IIEditorToolContextMenus)
            {
                if (provider is IImageOpen) continue;
                // This provider publishes a Copilot snapshot on right click. Listing tools must not publish one.
                if (providers != null && provider is EditorTools.AppCommand.ZoomEditorToolContextMenu) continue;
                Add(provider, provider.GetContextMenuItems(hasImage));
            }
            return metadata;

            void Add(IIEditorToolContextMenu provider, List<MenuItemMetadata> items)
            {
                if (providers != null)
                    foreach (var item in items) providers[item] = provider;
                metadata.AddRange(items);
            }
        }

        internal IReadOnlyList<AnalysisAction> GetAnalysisActions(WorkbenchMode mode = WorkbenchMode.Analysis)
        {
            if (!_context.DrawCanvas.HasImage || _context.ProcessingContext.IsDisposed) return [];
            List<AnalysisAction> actions = [];
            Dictionary<MenuItemMetadata, IIEditorToolContextMenu> providers = [];
            string rootId = mode == WorkbenchMode.Processing ? "Algorithms" : "AlgorithmsCall";
            foreach (var root in BuildMenu(GetStandardItems(hasImage: true, providers), rootId))
            {
                foreach (var child in root.Children)
                {
                    if (child.Children.Length == 0)
                    {
                        AddAction(child, Label(root), "");
                        continue;
                    }
                    string group = Label(child);
                    foreach (var entry in child.Children) AddAction(entry, group, "");
                }
            }
            return actions;

            static string Label(MenuEntry entry) => (entry.Item.Header ?? entry.Item.GuidId ?? "").Trim().TrimEnd('.', '…').TrimEnd();

            void AddAction(MenuEntry entry, string group, string prefix)
            {
                string title = prefix + Label(entry);
                if (entry.Children.Length != 0)
                {
                    foreach (var child in entry.Children) AddAction(child, group, title + " · ");
                }
                else if (entry.Item.Command is { } command)
                {
                    string? id = entry.Item.GuidId;
                    if (string.IsNullOrWhiteSpace(id) || id == Guid.Empty.ToString()) id = $"{group}/{title}";
                    actions.Add(new AnalysisAction(id, title, group, command, _context, providers.GetValueOrDefault(entry.Item)));
                }
            }
        }

        internal static bool CanExecute(ICommand? command, ImageView target) => command is RoutedCommand routed
            ? routed.CanExecute(null, target)
            : command?.CanExecute(null) ?? true;

        private sealed record MenuEntry(MenuItemMetadata Item, MenuEntry[] Children);

        private MenuEntry[] BuildMenu(IEnumerable<MenuItemMetadata> metadata, string? rootId = null)
        {
            var groups = metadata.Where(item => item.Visibility == Visibility.Visible && item.OwnerGuid != null)
                .OrderBy(item => item.Order)
                .GroupBy(item => item.OwnerGuid!)
                .ToDictionary(group => group.Key);

            return BuildChildren(MenuItemConstants.Menu, rootId);

            MenuEntry[] BuildChildren(string ownerGuid, string? onlyId = null)
            {
                if (!groups.Remove(ownerGuid, out var children)) return [];
                List<MenuEntry> entries = [];
                foreach (MenuItemMetadata item in children)
                {
                    if (onlyId != null && item.GuidId != onlyId) continue;
                    if (!CanExecute(item.Command, _context.ImageView)) continue;
                    MenuEntry[] nested = item.GuidId != null ? BuildChildren(item.GuidId) : [];
                    if (item.Command != null || nested.Length != 0) entries.Add(new(item, nested));
                }
                return entries.ToArray();
            }
        }

        private void AddMetadataItems(IEnumerable<MenuItemMetadata> metadata)
        {
            AddItems(_context.ContextMenu.Items, BuildMenu(metadata));

            void AddItems(ItemCollection destination, MenuEntry[] entries)
            {
                int? previousOrder = null;
                foreach (var (item, nested) in entries)
                {
                    MenuItem menuItem = new()
                    {
                        Header = item.Header,
                        Icon = item.Icon,
                        InputGestureText = item.InputGestureText,
                        CommandTarget = item.Command is RoutedCommand ? _context.ImageView : null,
                        Command = item.Command,
                        Tag = item,
                        IsChecked = item.IsChecked ?? false,
                    };

                    if (nested.Length != 0) AddItems(menuItem.Items, nested);
                    if ((previousOrder is int order && item.Order - order > 4)
                        || (previousOrder == null && destination.Count > 0 && destination[destination.Count - 1] is not Separator))
                    {
                        destination.Add(new Separator());
                    }
                    destination.Add(menuItem);
                    previousOrder = item.Order;
                }
            }
        }

    }
}
