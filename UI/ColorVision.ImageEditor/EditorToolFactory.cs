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
        private readonly List<IEditorTool> _imageOpenEditorTools = new();
        private object? _currentImageOpen;
        private long _imageOpenToolsGeneration;
        private bool _disposed;

        public T? GetIEditorTool<T>() where T : IEditorTool => GetEffectiveEditorTools().OfType<T>().FirstOrDefault();

        public IEditorTool? GetIEditorTool(string guidId)
        {
            if (string.IsNullOrWhiteSpace(guidId))
            {
                return null;
            }

            return GetEffectiveEditorTools().FirstOrDefault(tool => TryGetId(tool, out string? id) && string.Equals(id, guidId, StringComparison.Ordinal));
        }

        public ObservableCollection<IEditorTool> IEditorTools { get; set; } = new ObservableCollection<IEditorTool>();
        public ObservableCollection<IIEditorToolContextMenu> IIEditorToolContextMenus { get; set; } = new ObservableCollection<IIEditorToolContextMenu>();
        public ObservableCollection<IImageComponent> IImageComponents { get; set; } = new ObservableCollection<IImageComponent>();
        public Dictionary<string, IImageOpen> IImageOpens { get; set; }
        public ObservableCollection<IDVContextMenu> ContextMenuProviders { get; set; } = new ObservableCollection<IDVContextMenu>();

        public IEditorToolFactory(ImageView imageView, EditorContext context)
            : this(imageView, context, AssemblyService.Instance ?? AssemblyHandler.Instance) { }

        internal IEditorToolFactory(ImageView imageView, EditorContext context, IAssemblyService assemblyService)
        {
            _toolbarComposer = new EditorToolbarComposer(imageView.GetRegionToolBar, context.DrawCanvas);
            _context = context;
            LoadExtensions(ContextMenuProviders, allowDefault: true, menu: true);
            LoadExtensions(IIEditorToolContextMenus, allowDefault: false, menu: true);
            LoadExtensions(IEditorTools, allowDefault: false, menu: false);
            foreach (var component in assemblyService.LoadImplementations<IImageComponent>())
                IImageComponents.Add(component);

            IImageOpens = ImageOpenRegistry.Create(assemblyService.GetImplementationTypes(typeof(IImageOpen)), context);

            RefreshToolBars();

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

        private static bool TryGetId(IEditorTool tool, out string? id)
        {
            try
            {
                id = tool.GuidId;
                return true;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.Warn($"Skip editor tool {tool.GetType().FullName} with unreadable ID.", ex);
                id = null;
                return false;
            }
        }

        public IReadOnlyList<IEditorTool> GetEffectiveEditorTools()
        {
            List<IEditorTool> effectiveTools = new();
            HashSet<string> overriddenGuids = new(StringComparer.Ordinal);

            foreach (IEditorTool tool in _imageOpenEditorTools)
            {
                if (!TryGetId(tool, out string? id)) continue;
                effectiveTools.Add(tool);
                if (!string.IsNullOrWhiteSpace(id))
                    overriddenGuids.Add(id);
            }

            foreach (IEditorTool tool in IEditorTools)
            {
                if (!TryGetId(tool, out string? id) || (!string.IsNullOrWhiteSpace(id) && overriddenGuids.Contains(id)))
                {
                    continue;
                }

                effectiveTools.Add(tool);
            }

            return effectiveTools;
        }

        // Keep the existing method signature for independently built image plugins.
        public void ApplyImageOpenTools(IImageOpen? imageOpen)
            => ApplyImageContentTools(imageOpen == null ? null : _context.ImageView.ImageContentCapability ?? (object)imageOpen);

        internal bool ApplyImageContentTools(object? imageOpen)
        {
            long generation = ++_imageOpenToolsGeneration;
            if (_disposed) return false;
            IReadOnlyList<IEditorTool> previousTools = GetEffectiveEditorTools();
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

            _currentImageOpen = imageOpen;
            _imageOpenEditorTools.Clear();
            _imageOpenEditorTools.AddRange(incomingTools);

            // Removing a button does not stop its tool's input handlers or overlays.
            HashSet<IEditorTool> effectiveTools = new(GetEffectiveEditorTools(), ReferenceEqualityComparer.Instance);
            foreach (IEditorToggleTool tool in previousTools.OfType<IEditorToggleTool>())
            {
                if (!effectiveTools.Contains(tool))
                    tool.IsChecked = false;
                if (!IsCurrentImageOpenTools(generation)) return false;
            }

            RefreshToolBars();
            if (!IsCurrentImageOpenTools(generation)) return false;

            if (imageOpen is IImageOpenEditorToolLifecycle lifecycle)
            {
                lifecycle.OnEditorToolsActivated(_context);
            }
            return IsCurrentImageOpenTools(generation);
        }

        private bool IsCurrentImageOpenTools(long generation)
            => !_disposed && _imageOpenToolsGeneration == generation;

        public void RefreshToolBars() => _toolbarComposer.Refresh(GetEffectiveEditorTools());

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ++_imageOpenToolsGeneration;
            object? previousOwner = _currentImageOpen;
            _currentImageOpen = null;
            HashSet<IDisposable> disposableTools = new(IEditorTools.Concat(_imageOpenEditorTools).OfType<IDisposable>(), ReferenceEqualityComparer.Instance);
            _imageOpenEditorTools.Clear();
            try
            {
                if (previousOwner is IImageOpenEditorToolLifecycle lifecycle)
                    lifecycle.OnEditorToolsDeactivated(_context);
            }
            finally
            {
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
        public static FrameworkElement GenIEditorTool(IEditorTool editorTool) => EditorToolbarComposer.CreateToolControl(editorTool);

        /// <summary>
        /// 尝试从资源中查找并返回图像
        /// </summary>
        public static Image TryFindResource(string resourcePath) => EditorToolbarComposer.CreateResourceImage(resourcePath);
    }
}
