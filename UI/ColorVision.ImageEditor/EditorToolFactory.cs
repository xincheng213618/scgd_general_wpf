using ColorVision.Algorithms;
using ColorVision.ImageEditor.Abstractions;
using ColorVision.ImageEditor.Algorithms;
using ColorVision.ImageEditor.Draw;
using ColorVision.ImageEditor.Tooling;
using ColorVision.UI;
using log4net;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.ImageEditor
{   
    /// <summary>
    /// 编辑器工具工厂 - 负责发现、创建和初始化编辑器工具
    /// </summary>
    public class IEditorToolFactory : IDisposable
    {
        private static readonly ILog Log = LogManager.GetLogger(typeof(IEditorToolFactory));
        private static readonly Type[] SupportedContextTypes =
        {
            typeof(EditorContext),
            typeof(DrawEditorContext),
            typeof(ImageProcessingContext),
            typeof(DrawCanvas),
            typeof(TextEditingContext),
            typeof(ImageViewConfig),
        };

        private readonly EditorToolbarComposer _toolbarComposer;
        private readonly EditorContext _context;
        private IReadOnlyList<IEditorTool> _imageOpenEditorTools = [];
        private EditorToolSet _published = EditorToolSet.Empty;
        private readonly HashSet<IEditorToggleTool> _retiring = new(ReferenceEqualityComparer.Instance);
        private object? _currentImageOpen;
        private long _imageOpenToolsGeneration;
        private long _toolbarRevision;
        private int _refreshDepth;
        private bool _querying;
        private bool _disposed;
        private bool _toolsPending;

        // Old binary callers expect the first assignable tool, including derived drawing tools.
        public T? GetIEditorTool<T>() where T : IEditorTool => QueryTools().Entries.Select(e => e.Tool).OfType<T>().FirstOrDefault();

        public IEditorTool? GetIEditorTool(string guidId)
        {
            if (string.IsNullOrWhiteSpace(guidId))
            {
                return null;
            }

            return QueryTools().Entries.FirstOrDefault(e => e.LegacyId == guidId).Tool;
        }

        /// <summary>Find one implementation. Ambiguous registrations return null and are logged.</summary>
        public IEditorTool? GetToolById(string toolId) => string.IsNullOrWhiteSpace(toolId) ? null :
            QueryTools().FindUnique(entry => entry.ToolId == toolId, toolId);

        /// <summary>Find the current implementation in a replaceable slot.</summary>
        public IEditorTool? GetToolBySlot(string slotId) => string.IsNullOrWhiteSpace(slotId) ? null :
            QueryTools().FindUnique(entry => entry.SlotId == slotId, slotId);

        /// <summary>Match the exact runtime type, never a derived tool such as ArrowManager for LineManager.</summary>
        public T? GetExactTool<T>() where T : class, IEditorTool =>
            QueryTools().FindUnique(static entry => entry.Tool.GetType() == typeof(T), typeof(T).Name) as T;

        public ObservableCollection<IEditorTool> IEditorTools { get; set; } = new ObservableCollection<IEditorTool>();
        public ObservableCollection<IIEditorToolContextMenu> IIEditorToolContextMenus { get; set; } = new ObservableCollection<IIEditorToolContextMenu>();
        public ObservableCollection<IImageComponent> IImageComponents { get; set; } = new ObservableCollection<IImageComponent>();
        public Dictionary<string, IImageOpen> IImageOpens { get; set; }
        public ObservableCollection<IDVContextMenu> ContextMenuProviders { get; set; } = new ObservableCollection<IDVContextMenu>();

        public IEditorToolFactory(ImageView imageView, EditorContext context)
        {
            var assemblyService = AssemblyService.Instance ?? AssemblyHandler.Instance;
            _toolbarComposer = new EditorToolbarComposer(imageView.GetRegionToolBar, context.DrawCanvas);
            _context = context;
            _toolsPending = imageView.IsFileViewer;
            if (!_toolsPending) LoadEditorTools();
            foreach (var component in assemblyService.LoadImplementations<IImageComponent>())
                IImageComponents.Add(component);

            IImageOpens = ImageOpenRegistry.Create(assemblyService.GetImplementationTypes(typeof(IImageOpen)), context);

            if (!_toolsPending) RefreshToolBars();
        }

        internal void EnsureFileTools()
        {
            if (!_toolsPending || _disposed) return;
            _toolsPending = false;
            try
            {
                LoadEditorTools();
                RefreshToolBars();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.Error("Could not initialize the file viewer tools.", ex);
            }
        }

        private void LoadEditorTools()
        {
            var assemblyService = AssemblyService.Instance ?? AssemblyHandler.Instance;
            var context = _context;
            LoadExtensions(ContextMenuProviders, allowDefault: true, menu: true);
            LoadExtensions(IIEditorToolContextMenus, allowDefault: false, menu: true);
            LoadExtensions(IEditorTools, allowDefault: false, menu: false);

            void LoadExtensions<T>(ICollection<T> destination, bool allowDefault, bool menu)
            {
                foreach (Type type in assemblyService.GetImplementationTypes(typeof(T)))
                {
                    try
                    {
                        object? instance = CreateContextBoundInstance(type, context);
                        if (instance == null && allowDefault && type.GetConstructor(Type.EmptyTypes) != null)
                            instance = Activator.CreateInstance(type);
                        if (instance is T item && (!menu || IsAlgorithmMenuExecutable(item, context)))
                            destination.Add(item);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        Log.Warn($"Skip {typeof(T).Name} from {type.FullName} during view creation.", ex);
                    }
                }
            }
        }

        internal void ExecuteComponents()
        {
            foreach (var component in IImageComponents.ToArray())
            {
                try { component.Execute(_context.ImageView); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Log.Warn($"Image component {component.GetType().FullName} failed to initialize.", ex);
                }
            }
        }

        private EditorToolSet QueryTools()
        {
            if (_disposed) return EditorToolSet.Empty;
            if (_toolsPending && _context.ImageView.Dispatcher.CheckAccess()) EnsureFileTools();
            if (_querying || _published.Matches(IEditorTools)) return _published;
            // Existing plugins can add/remove tools and query them before explicitly refreshing the UI.
            long revision = _toolbarRevision;
            _querying = true;
            try { return EditorToolSet.Resolve(IEditorTools, _imageOpenEditorTools, () => revision == _toolbarRevision) ?? _published; }
            finally { _querying = false; }
        }

        public IReadOnlyList<IEditorTool> GetEffectiveEditorTools() => QueryTools().Entries.Select(e => e.Tool).ToArray();

        // Keep the existing method signature for independently built image plugins.
        public void ApplyImageOpenTools(IImageOpen? imageOpen)
            => ApplyImageContentTools(imageOpen == null ? null : _context.ImageView.ImageContentCapability ?? (object)imageOpen);

        internal bool ApplyImageContentTools(object? imageOpen)
        {
            if (_disposed) return false;
            long generation = ++_imageOpenToolsGeneration;
            ++_toolbarRevision;
            object? previousOwner = _currentImageOpen;
            // Keep accepted tools until commit so a reentrant replacement can retire their toggles.
            // Detach their owner first; its callback must not recursively deactivate it again.
            _currentImageOpen = null;
            if (previousOwner is IImageOpenEditorToolLifecycle previousLifecycle)
            {
                previousLifecycle.OnEditorToolsDeactivated(_context);
                if (!IsCurrentImageOpenTools(generation)) return false;
            }

            List<IEditorTool> incomingTools = new();
            if (imageOpen is IImageOpenEditorToolProvider provider)
            {
                IEnumerable<IEditorTool> provided = provider.GetEditorTools();
                if (!IsCurrentImageOpenTools(generation)) return false;
                using (IEnumerator<IEditorTool> enumerator = provided.GetEnumerator())
                {
                    if (!IsCurrentImageOpenTools(generation)) return false;
                    while (true)
                    {
                        bool hasNext = enumerator.MoveNext();
                        if (!IsCurrentImageOpenTools(generation)) return false;
                        if (!hasNext) break;
                        IEditorTool tool = enumerator.Current;
                        if (!IsCurrentImageOpenTools(generation)) return false;
                        if (tool != null) incomingTools.Add(tool);
                    }
                }
                // Iterator disposal is also extension code.
                if (!IsCurrentImageOpenTools(generation)) return false;
            }

            var tools = EditorToolSet.Resolve(IEditorTools, incomingTools, () => IsCurrentImageOpenTools(generation));
            if (tools == null) return false;
            _currentImageOpen = imageOpen;
            _imageOpenEditorTools = incomingTools;
            RefreshToolBars(allowReuse: true, tools);
            if (!IsCurrentImageOpenTools(generation)) return false;

            if (imageOpen is IImageOpenEditorToolLifecycle lifecycle)
                lifecycle.OnEditorToolsActivated(_context);
            return IsCurrentImageOpenTools(generation);
        }

        private void RefreshToolBars(bool allowReuse, EditorToolSet? tools = null)
        {
            if (_disposed) return;
            long revision = ++_toolbarRevision;
            bool IsCurrent() => !_disposed && _toolbarRevision == revision;
            _refreshDepth++;
            try
            {
                tools ??= EditorToolSet.Resolve(IEditorTools, _imageOpenEditorTools, IsCurrent);
                if (tools == null) return;
                ChangeActiveTools(tools);
                if (IsCurrent() && !_toolsPending)
                    _toolbarComposer.Refresh(tools.Entries, allowReuse, IsCurrent);
            }
            finally { _refreshDepth--; }
        }

        private void ChangeActiveTools(EditorToolSet tools)
        {
            // A notification can publish another set synchronously. Give it the remaining work,
            // excluding any tools that have become active again. Never retire the same instance twice.
            foreach (var entry in _published.Entries)
            {
                // On final shutdown disposable tools own their teardown. A view-backed toggle
                // such as edit mode would otherwise write a new user preference while closing.
                if (entry.Tool is IEditorToggleTool old && (!_disposed || old is not IDisposable)) _retiring.Add(old);
            }
            foreach (var entry in tools.Entries)
                if (entry.Tool is IEditorToggleTool active) _retiring.Remove(active);
            _published = tools;
            while (_retiring.Count > 0)
            {
                var tool = _retiring.First();
                _retiring.Remove(tool);
                try { tool.IsChecked = false; }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    Log.Warn($"Failed to deactivate editor tool {tool.GetType().FullName}.", ex);
                }
            }
        }

        private bool IsCurrentImageOpenTools(long generation)
            => !_disposed && _imageOpenToolsGeneration == generation;

        /// <summary>Apply this view's placement overrides without changing other views or the content lifecycle.
        /// Passing null restores tool defaults.</summary>
        public void SetToolbarLayout(IReadOnlyDictionary<string, EditorToolPlacement>? layout)
        {
            if (_disposed || !_toolbarComposer.SetLayout(layout)) return;
            RefreshToolBars(allowReuse: true);
        }

        public void RefreshToolBars()
        {
            // An extension may ask for another refresh from its own factory or property getter.
            // Coalesce that request, while still allowing new content and layout to supersede us.
            if (_refreshDepth == 0) RefreshToolBars(allowReuse: false);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ++_imageOpenToolsGeneration;
            ++_toolbarRevision;
            object? previousOwner = _currentImageOpen;
            _currentImageOpen = null;
            HashSet<IDisposable> disposableTools = new(IEditorTools.Concat(_imageOpenEditorTools).OfType<IDisposable>(), ReferenceEqualityComparer.Instance);
            _imageOpenEditorTools = [];
            try
            {
                if (previousOwner is IImageOpenEditorToolLifecycle lifecycle)
                    lifecycle.OnEditorToolsDeactivated(_context);
            }
            finally
            {
                ChangeActiveTools(EditorToolSet.Empty);
                _toolbarComposer.Clear();
                foreach (IDisposable item in disposableTools)
                {
                    try { item.Dispose(); }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        Log.Warn($"Failed to release editor tool {item.GetType().FullName}.", ex);
                    }
                }
                GC.SuppressFinalize(this);
            }
        }

        private static bool IsAlgorithmMenuExecutable(object instance, EditorContext context)
        {
            if (instance is not IAlgorithmCatalogBoundMenu algorithmMenu) return true;
            AlgorithmRuntime runtime = context.ProcessingContext.AlgorithmRuntime;
            return runtime.Catalog.TryResolve(algorithmMenu.AlgorithmId, out AlgorithmDescriptor? descriptor)
                && descriptor != null
                && StandardAlgorithmAdapterContract.IsCompatible(descriptor)
                && StandardAlgorithmAdapterContract.TryGetInteractiveRequiredCapabilities(
                    descriptor,
                    algorithmMenu.PlannedInputCount,
                    algorithmMenu.RequiresRoi,
                    algorithmMenu.RequiredCapabilities,
                    out AlgorithmHostCapabilities required)
                && runtime.CanExecuteDescriptor(descriptor, required);
        }

        private static object? CreateContextBoundInstance(Type type, EditorContext context)
        {
            ConstructorInfo? ctor = SelectContextConstructor(type);
            return ctor == null
                ? null
                : ctor.Invoke(ctor.GetParameters().Select(parameter => ResolveContextArgument(parameter.ParameterType, context)).ToArray());
        }

        private static ConstructorInfo? SelectContextConstructor(Type type)
        {
            return type.GetConstructors()
                .Where(ctor =>
                {
                    ParameterInfo[] parameters = ctor.GetParameters();
                    return parameters.Length > 0 && parameters.All(parameter => CanResolveContextType(parameter.ParameterType));
                })
                .OrderByDescending(ctor => ctor.GetParameters().Length)
                .FirstOrDefault();
        }

        private static bool CanResolveContextType(Type contextType)
        {
            return SupportedContextTypes.Contains(contextType);
        }

        private static object ResolveContextArgument(Type contextType, EditorContext context)
        {
            if (contextType == typeof(DrawEditorContext))
            {
                return context.DrawEditorContext;
            }

            if (contextType == typeof(EditorContext))
            {
                return context;
            }

            if (contextType == typeof(ImageProcessingContext))
            {
                return context.ProcessingContext;
            }

            if (contextType == typeof(DrawCanvas))
            {
                return context.DrawEditorContext.DrawCanvas;
            }

            if (contextType == typeof(TextEditingContext))
            {
                return context.TextEditingContext;
            }

            if (contextType == typeof(ImageViewConfig))
            {
                return context.Config;
            }

            throw new InvalidOperationException($"Unsupported context type: {contextType.FullName}");
        }

        /// <summary>
        /// 生成编辑器工具的 UI 元素
        /// </summary>
        /// <returns>Button 或 ToggleButton</returns>
        public static FrameworkElement GenIEditorTool(IEditorTool editorTool) => EditorToolPresenter.CreateStandalone(editorTool);

        /// <summary>
        /// 尝试从资源中查找并返回图像
        /// </summary>
        public static Image TryFindResource(string resourcePath) => EditorToolbarComposer.CreateResourceImage(resourcePath);
    }
}
