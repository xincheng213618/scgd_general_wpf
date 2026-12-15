using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace ColorVision.UI
{
    public enum ModuleKind
    {
        BuiltIn,
        Plugin
    }

    public sealed record ModuleRegistration(string Id, ModuleKind Kind, Assembly Assembly);

    /// <summary>
    /// Records the assemblies that intentionally contribute application modules.
    /// Built-in modules register through compile-time type references; external
    /// plugins register after their assemblies have been loaded by PluginLoader.
    /// </summary>
    public sealed class ModuleCatalog
    {
        private readonly Func<Assembly, Action?> _register;
        private readonly Dictionary<string, ModuleRegistration> _registrations = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _lock = new();
        private bool _isSealed;

        public ModuleCatalog(IAssemblyService assemblyService)
        {
            ArgumentNullException.ThrowIfNull(assemblyService);
            _register = assembly =>
            {
                assemblyService.RegisterAssembly(assembly);
                return null;
            };
        }

        private ModuleCatalog(Func<Assembly, Action?> register) => _register = register;

        /// <summary>
        /// The host supplies its private registration path. The returned notification runs only
        /// after both the catalog and discovery have committed, with neither lock held.
        /// </summary>
        public static ModuleCatalog CreateForHost(Func<Assembly, Action?> register) =>
            new(register ?? throw new ArgumentNullException(nameof(register)));

        public bool IsSealed
        {
            get
            {
                lock (_lock)
                    return _isSealed;
            }
        }

        public IReadOnlyList<ModuleRegistration> Registrations
        {
            get
            {
                lock (_lock)
                    return _registrations.Values.ToArray();
            }
        }

        public void AddBuiltIn(string id, Assembly assembly) => Add(id, ModuleKind.BuiltIn, assembly);

        public void AddPlugin(string id, Assembly assembly) => Add(id, ModuleKind.Plugin, assembly);

        public void Seal()
        {
            lock (_lock)
                _isSealed = true;
        }

        private void Add(string id, ModuleKind kind, Assembly assembly)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
            ArgumentNullException.ThrowIfNull(assembly);

            string key = $"{kind}:{id}";
            Action? notify;
            lock (_lock)
            {
                if (_isSealed)
                    throw new InvalidOperationException("The module catalog is sealed and cannot accept additional modules.");

                if (_registrations.TryGetValue(key, out ModuleRegistration? existing))
                {
                    if (!ReferenceEquals(existing.Assembly, assembly))
                        throw new InvalidOperationException($"Module '{id}' is already registered with a different assembly.");

                    return;
                }

                _registrations.Add(key, new ModuleRegistration(id, kind, assembly));
                try { notify = _register(assembly); }
                catch
                {
                    _registrations.Remove(key);
                    throw;
                }
            }

            notify?.Invoke();
        }
    }
}
