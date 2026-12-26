#pragma warning disable CS8602
using log4net;
using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Windows;

namespace ColorVision.UI
{
    /// <summary>
    /// Extension methods for Application to access assembly services
    /// </summary>
    public static class AssemblyHandlerExtensions
    {
        /// <summary>
        /// Gets all filtered custom assemblies from the application domain
        /// </summary>
        public static Assembly[] GetAssemblies(this Application application)
        {
            return AssemblyHandler.Instance.GetAssemblies();
        }
    }

    /// <summary>
    /// Manages assembly loading, filtering, and type discovery with caching for performance
    /// </summary>
    public class AssemblyHandler: IAssemblyService
    {
        private static readonly ILog Log = LogManager.GetLogger(typeof(AssemblyHandler));
        private static readonly Lazy<AssemblyHandler> LazyInstance = new(() =>
        {
            var handler = new AssemblyHandler(registeredAssembliesOnly: false);
            AssemblyService.SetInstance(handler);
            return handler;
        });
        /// <summary>
        /// Gets the singleton instance of AssemblyHandler
        /// </summary>
        public static AssemblyHandler Instance => LazyInstance.Value;

        public static AssemblyHandler GetInstance() => Instance;

        // Prefixes for system assemblies to exclude from discovery
        private static readonly HashSet<string> ExcludedAssemblyPrefixes = new(StringComparer.OrdinalIgnoreCase)
        {
            "System.", "Microsoft.", "netstandard", "WindowsBase",
            "PresentationCore", "PresentationFramework", "mscorlib",
            "Newtonsoft", "EntityFramework", "log4net", "HandyControl"
        };

        private volatile Assembly[]? _assemblies;
        // Writers publish under _assembliesLock. AssemblyLoad can run inside GetTypes on another
        // thread while discovery holds that lock, so the diagnostic callback needs a lock-free read.
        private volatile Assembly[] _registeredAssemblies = [];
        private ConcurrentDictionary<Assembly, IReadOnlyList<Type>> _assemblyTypeCache = new();
        private ConcurrentDictionary<Assembly, IReadOnlyList<Type>> _partialTypeCache = new();
        private long _discoveryVersion;
        internal long DiscoveryVersion => Volatile.Read(ref _discoveryVersion);
        private ConcurrentDictionary<Type, IReadOnlyList<Type>> _implementationTypeCache = new();
        private readonly object _assembliesLock = new();
        private bool _registeredAssembliesOnly;
        private bool _catalogOwnsRegistration;

        public event EventHandler? AssembliesChanged;

        /// <summary>
        /// Restricts discovery to explicitly registered assemblies, i.e. the host's module catalog.
        /// Without this switch every loaded assembly under the application directory is scanned,
        /// which keeps tests and standalone hosts working without a catalog.
        /// </summary>
        public void UseRegisteredAssembliesOnly()
        {
            bool hasSnapshot;
            lock (_assembliesLock)
            {
                if (_registeredAssembliesOnly)
                    return;
                _registeredAssembliesOnly = true;
                hasSnapshot = _assemblies != null;
            }

            AppDomain.CurrentDomain.AssemblyLoad += (_, e) => WarnIfUnregisteredContributor(e.LoadedAssembly);
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                WarnIfUnregisteredContributor(assembly);

            if (hasSnapshot)
                RefreshAssemblies();
        }

        /// <summary>
        /// Catalog-only discovery silently skips a first-party assembly that was never registered,
        /// so report application-directory assemblies that reference the extension contracts.
        /// Plugin assemblies are excluded because PluginLoader registers them right after loading.
        /// </summary>
        private void WarnIfUnregisteredContributor(Assembly assembly)
        {
            try
            {
                if (_registeredAssemblies.Contains(assembly)) return;

                string? name = assembly.GetName().Name;
                if (!IsCustomAssembly(name, assembly) || !TryGetAssemblyLocation(assembly, out string? location))
                    return;

                string pluginDirectory = EnsureTrailingDirectorySeparator(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Plugins"));
                if (location!.StartsWith(pluginDirectory, StringComparison.OrdinalIgnoreCase))
                    return;

                if (assembly.GetReferencedAssemblies().Any(reference => reference.Name is "ColorVision.Common" or "ColorVision.UI"))
                    Log.Warn($"Assembly '{name}' references ColorVision extension contracts but is not registered in the module catalog; its extensions are not discovered.");
            }
            catch (Exception ex)
            {
                Log.Debug($"Could not inspect assembly '{assembly.FullName}' for catalog registration.", ex);
            }
        }

        internal AssemblyHandler(bool registeredAssembliesOnly) => _registeredAssembliesOnly = registeredAssembliesOnly;

        /// <summary>
        /// Establishes the main application's only module writer. Standalone hosts can continue
        /// registering assemblies directly without creating an application catalog.
        /// </summary>
        public ModuleCatalog CreateHostCatalog(Action<ModuleCatalog> registerBuiltIns)
        {
            ArgumentNullException.ThrowIfNull(registerBuiltIns);
            bool invalidate;
            lock (_assembliesLock)
            {
                if (_catalogOwnsRegistration)
                    throw new InvalidOperationException("This discovery service already has a host catalog.");
                _catalogOwnsRegistration = true;
                _registeredAssemblies = [];
                invalidate = _assemblies != null;
                if (invalidate)
                {
                    _assemblies = null;
                    Volatile.Write(ref _implementationTypeCache, new());
                    Interlocked.Increment(ref _discoveryVersion);
                }
            }

            var catalog = ModuleCatalog.CreateForHost(assembly => RegisterCore(assembly, fromCatalog: true));
            registerBuiltIns(catalog);
            UseRegisteredAssembliesOnly();
            if (invalidate) NotifyAssembliesChanged();
            return catalog;
        }

        public void RegisterAssembly(Assembly assembly) => RegisterCore(assembly, fromCatalog: false)?.Invoke();

        private Action? RegisterCore(Assembly assembly, bool fromCatalog)
        {
            ArgumentNullException.ThrowIfNull(assembly);
            if (assembly.IsDynamic)
                throw new ArgumentException("Dynamic assemblies cannot be registered as application modules.", nameof(assembly));

            bool changed = false;
            lock (_assembliesLock)
            {
                if (_registeredAssemblies.Contains(assembly)) return null;
                if (_catalogOwnsRegistration && !fromCatalog)
                    throw new InvalidOperationException("Register additional modules through the host module catalog before it is sealed.");

                // A new module can make a previously missing dependency resolvable.
                bool retryPartial = ResetPartialTypes();
                changed = _assemblies != null && retryPartial;
                if (_assemblies != null
                    && !_assemblies.Contains(assembly)
                    && IsCustomAssembly(assembly.GetName().Name, assembly)
                    && TryLoadAssemblyTypes(assembly, out _))
                {
                    _assemblies = _assemblies.Append(assembly).ToArray();
                    changed = true;
                }
                _registeredAssemblies = [.. _registeredAssemblies, assembly];
                Volatile.Write(ref _implementationTypeCache, new());
                if (changed) Interlocked.Increment(ref _discoveryVersion);
            }

            return changed ? NotifyAssembliesChanged : null;
        }

        private bool ResetPartialTypes() => !Interlocked.Exchange(ref _partialTypeCache, new()).IsEmpty;

        private void NotifyAssembliesChanged()
        {
            if (AssembliesChanged is not { } subscribers) return;
            foreach (EventHandler subscriber in subscribers.GetInvocationList())
            {
                try { subscriber(this, EventArgs.Empty); }
                catch (Exception ex)
                {
                    // Registration is already committed. A failing consumer must not leave the
                    // module catalog or the caches of later subscribers out of sync.
                    Log.Error($"Assembly change subscriber '{subscriber.Method.DeclaringType?.FullName}' failed.", ex);
                }
            }
        }

        /// <summary>
        /// Determines if an assembly is a custom (non-framework) assembly
        /// </summary>
        private static bool IsCustomAssembly(string? assemblyName, Assembly assembly)
        {
            if (string.IsNullOrWhiteSpace(assemblyName))
                return false;

            // Exclude system/framework assemblies by prefix
            if (ExcludedAssemblyPrefixes.Any(prefix =>
                assemblyName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            // Exclude dynamic assemblies
            if (assembly.IsDynamic)
                return false;

            // Only include assemblies from the application base directory
            if (!TryGetAssemblyLocation(assembly, out string? location))
                return false;

            string baseDirectory = EnsureTrailingDirectorySeparator(AppDomain.CurrentDomain.BaseDirectory);
            return location.StartsWith(baseDirectory, StringComparison.OrdinalIgnoreCase);
        }
        /// <summary>
        /// Safely attempts to get the assembly location
        /// </summary>
        private static bool TryGetAssemblyLocation(Assembly assembly, out string? location)
        {
            location = null;
            try
            {
                location = assembly.Location;
                return !string.IsNullOrEmpty(location);
            }
            catch (NotSupportedException ex)
            {
                if (Log.IsDebugEnabled)
                    Log.Debug($"Cannot get location for assembly '{assembly.FullName}' (may be dynamic): {ex.Message}");
                return false;
            }
            catch (Exception ex)
            {
                if (Log.IsWarnEnabled)
                    Log.Warn($"Error getting location for assembly '{assembly.FullName}': {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Ensures a path ends with a directory separator
        /// </summary>
        private static string EnsureTrailingDirectorySeparator(string path)
        {
            if (string.IsNullOrEmpty(path))
                return path;

            char lastChar = path[^1];
            if (lastChar != Path.DirectorySeparatorChar && lastChar != Path.AltDirectorySeparatorChar)
                return path + Path.DirectorySeparatorChar;

            return path;
        }

        /// <summary>
        /// Warm the built-in type cache without publishing a discovery snapshot or
        /// constructing extensions. Plugin registration and discovery stay on their normal path.
        /// </summary>
        public Task PreloadBuiltInTypesAsync(ModuleCatalog catalog, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(catalog);
            var modules = catalog.Registrations;
            return Task.Run(() =>
            {
                foreach (var module in modules)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (module.Kind == ModuleKind.BuiltIn)
                        TryLoadAssemblyTypes(module.Assembly, out _, preload: true);
                }
            }, cancellationToken);
        }

        private bool TryLoadAssemblyTypes(Assembly assembly, out IReadOnlyList<Type> types, bool preload = false)
        {
            var complete = Volatile.Read(ref _assemblyTypeCache);
            var partial = Volatile.Read(ref _partialTypeCache);
            if (complete.TryGetValue(assembly, out types!) || partial.TryGetValue(assembly, out types!))
                return true;

            try
            {
                types = complete.GetOrAdd(assembly, Array.AsReadOnly(assembly.GetTypes()));
                return true;
            }
            catch (Exception) when (preload)
            {
                // A dependency may only become resolvable after plugins load. Leave
                // partial results and diagnostics to the regular discovery pass.
                types = [];
                return false;
            }
            catch (ReflectionTypeLoadException ex)
            {
                types = partial.GetOrAdd(assembly, Array.AsReadOnly(ex.Types.OfType<Type>().Where(IsMetadataResolvable).ToArray()));
                Log.Error($"Failed to load types from assembly '{assembly.FullName}': {ex.Message}", ex);
                return true;
            }
            catch (Exception ex)
            {
                types = Array.Empty<Type>();
                Log.Error($"Unexpected error loading types from assembly '{assembly.FullName}': {ex.Message}", ex);
                return false;
            }
        }

        /// <summary>
        /// A type that survived a partial load can still reference the missing dependency through an
        /// attribute or constructor signature, which makes discovery checks such as IsDefined or
        /// GetConstructor throw. Keep only types whose metadata every consumer can safely read.
        /// </summary>
        private static bool IsMetadataResolvable(Type type)
        {
            try
            {
                _ = type.GetCustomAttributesData().Select(attribute => attribute.AttributeType).ToArray();
                foreach (ConstructorInfo constructor in type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                    _ = constructor.GetParameters();
                return true;
            }
            catch (Exception ex)
            {
                Log.Warn($"Skip partially loadable type '{type.FullName}': {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Gets the cached loadable types for an application assembly.
        /// Assembly metadata is immutable after load, so sharing this snapshot avoids
        /// repeating RuntimeModule.GetTypes across every startup discovery surface.
        /// </summary>
        public IReadOnlyList<Type> GetTypes(Assembly assembly)
        {
            ArgumentNullException.ThrowIfNull(assembly);
            return TryLoadAssemblyTypes(assembly, out IReadOnlyList<Type> types)
                ? types
                : Array.Empty<Type>();
        }

        /// <summary>
        /// Refreshes and returns the filtered list of custom assemblies
        /// </summary>
        public Assembly[] RefreshAssemblies()
        {
            Assembly[] customAssemblies;
            bool changed;
            lock (_assembliesLock)
            {
                bool retryPartial = ResetPartialTypes();
                IEnumerable<Assembly> candidates = _registeredAssembliesOnly || _catalogOwnsRegistration
                    ? _registeredAssemblies
                    : AppDomain.CurrentDomain.GetAssemblies().Concat(_registeredAssemblies);
                customAssemblies = candidates
                    .Distinct()
                    .Where(assembly =>
                    {
                        string? name = assembly.GetName().Name;
                        return IsCustomAssembly(name, assembly) && TryLoadAssemblyTypes(assembly, out _);
                    })
                    .ToArray();

                changed = _assemblies != null && (retryPartial || !_assemblies.SequenceEqual(customAssemblies));
                _assemblies = customAssemblies;

                Volatile.Write(ref _implementationTypeCache, new());
                if (changed) Interlocked.Increment(ref _discoveryVersion);

                if (Log.IsDebugEnabled)
                    Log.Debug($"Loaded {customAssemblies.Length} custom assemblies");
            }

            if (changed) NotifyAssembliesChanged();
            return (Assembly[])customAssemblies.Clone();
        }

        /// <summary>
        /// Returns a copy so legacy array callers cannot replace an entry in the discovery cache.
        /// </summary>
        public Assembly[] GetAssemblies() => _assemblies is { } snapshot
            ? (Assembly[])snapshot.Clone()
            : RefreshAssemblies();

        /// <summary>
        /// Loads and instantiates all implementations of the specified interface type
        /// </summary>
        /// <typeparam name="T">The interface type to find implementations for</typeparam>
        /// <param name="args">Public constructor arguments. No arguments selects the parameterless constructor.</param>
        /// <returns>List of instantiated implementations</returns>
        /// <exception cref="ArgumentException">Thrown when T is not an interface type</exception>
        public List<T> LoadImplementations<T>(params object?[]? args) where T : class =>
            LoadImplementationsWithDiagnostics<T>(null, args);

        /// <summary>
        /// Creates fresh instances. A caller that tracks required contributions can also observe
        /// constructor failures, including a missing public constructor, without losing healthy siblings.
        /// </summary>
        public List<T> LoadImplementationsWithDiagnostics<T>(Action<Type, Exception>? onFailure, params object?[]? args) where T : class
        {
            var interfaceType = typeof(T);

            if (!interfaceType.IsInterface)
            {
                throw new ArgumentException(
                    $"Type parameter T must be an interface. Provided type: '{interfaceType.FullName}'",
                    nameof(T));
            }

            var instances = new List<T>();
            foreach (Type type in GetImplementationTypes(interfaceType))
            {
                try
                {
                    if (args is not { Length: > 0 })
                    {
                        if (type.GetConstructor(Type.EmptyTypes) == null)
                        {
                            if (onFailure == null) continue;
                            throw new MissingMethodException(type.FullName, ".ctor()");
                        }

                        instances.Add((T)Activator.CreateInstance(type)!);
                    }
                    else
                    {
                        instances.Add((T)Activator.CreateInstance(type, args)!);
                    }
                }
                catch (Exception ex)
                {
                    Exception cause = ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;
                    Log.Error($"Failed to create instance of '{type.FullName}': {cause.Message}", ex);
                    onFailure?.Invoke(type, cause);
                }
            }

            return instances;
        }

        /// <summary>
        /// Gets concrete, closed classes assignable to the service type from the shared cache.
        /// The cache is cleared whenever the discovered assembly set changes.
        /// </summary>
        public IReadOnlyList<Type> GetImplementationTypes(Type serviceType)
        {
            ArgumentNullException.ThrowIfNull(serviceType);
            // Initialize discovery before choosing a cache. The first refresh replaces the cache.
            if (_assemblies == null) _ = GetAssemblies();
            // An in-flight query may finish after registration or a refresh. Keep its result
            // in the old snapshot rather than repopulating the current cache with stale types.
            return Volatile.Read(ref _implementationTypeCache).GetOrAdd(serviceType, key =>
            {
                var implementationTypes = new List<Type>();
                var assemblies = _assemblies ?? GetAssemblies();

                foreach (var assembly in assemblies)
                {
                    implementationTypes.AddRange(GetTypes(assembly)
                        .Where(t => IsConcreteImplementation(t, key)));
                }

                if (Log.IsDebugEnabled)
                    Log.Debug($"Found {implementationTypes.Count} implementations of '{key.Name}'");

                return implementationTypes.AsReadOnly();
            });
        }

        private static bool IsConcreteImplementation(Type type, Type serviceType)
        {
            return type.IsClass
                   && !type.IsAbstract
                   && !type.ContainsGenericParameters
                   && serviceType.IsAssignableFrom(type);
        }

        /// <summary>
        /// Clears all internal caches
        /// </summary>
        public void ClearCaches()
        {
            lock (_assembliesLock)
            {
                _assemblies = null;
                Volatile.Write(ref _assemblyTypeCache, new());
                ResetPartialTypes();
                Volatile.Write(ref _implementationTypeCache, new());
                Interlocked.Increment(ref _discoveryVersion);
            }

            NotifyAssembliesChanged();
        }
    }

}
