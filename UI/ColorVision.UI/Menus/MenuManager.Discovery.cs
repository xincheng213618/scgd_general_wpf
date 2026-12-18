#pragma warning disable CA1720,CA1822,CA1854,CS8619
using System.Reflection;
using System.Windows.Input;

namespace ColorVision.UI.Menus
{
    public partial class MenuManager
    {
        private MenuTypeSnapshot EnsureTypeCaches()
        {
            if (_typeSnapshot is { } snapshot) return snapshot;
            lock (_typeCacheLock)
            {
                if (_typeSnapshot is { } built) return built;

                int generation = Volatile.Read(ref _typeSnapshotGeneration);
                var itemTypes = new List<Type>();
                var providerTypes = new List<Type>();
                var attributeTypes = new List<Type>();
                foreach (var assembly in _assemblies.GetAssemblies())
                {
                    foreach (var t in _assemblies.GetTypes(assembly))
                    {
                        // Member metadata can reference a missing dependency even when the type itself loaded;
                        // skip that type so it cannot abort the main window's whole menu.
                        try
                        {
                            if (!IsConcreteMenuCandidate(t)) continue;

                            if (typeof(IMenuItem).IsAssignableFrom(t))
                            {
                                AddInstantiableType(itemTypes, t, nameof(IMenuItem));
                            }
                            else if (typeof(IMenuItemProvider).IsAssignableFrom(t))
                            {
                                AddInstantiableType(providerTypes, t, nameof(IMenuItemProvider));
                            }
                            else if (t.IsDefined(typeof(MenuItemAttribute), false))
                            {
                                AddInstantiableType(attributeTypes, t, nameof(MenuItemAttribute));
                            }
                        }
                        catch (Exception ex)
                        {
                            log.Warn($"Skip menu discovery for {t.FullName}: {ex.Message}");
                        }
                    }
                }

                // A scan that raced with an assembly change is returned once but not cached.
                var result = new MenuTypeSnapshot(itemTypes.ToArray(), providerTypes.ToArray(), attributeTypes.ToArray());
                lock (_typeSnapshotPublicationLock)
                {
                    if (generation == _typeSnapshotGeneration)
                        _typeSnapshot = result;
                }
                return result;
            }
        }

        private static bool IsConcreteMenuCandidate(Type? type)
        {
            return type != null
                && type.IsClass
                && !type.IsAbstract
                && !type.IsInterface
                && !type.ContainsGenericParameters
                && !type.IsDefined(typeof(ObsoleteAttribute), inherit: false);
        }

        private static bool HasPublicParameterlessConstructor(Type type)
        {
            return type.GetConstructor(Type.EmptyTypes) != null;
        }

        private void AddInstantiableType(List<Type> cache, Type type, string discoveryKind)
        {
            if (HasPublicParameterlessConstructor(type))
            {
                cache.Add(type);
                return;
            }

            if (log.IsDebugEnabled)
                log.Debug($"Skip {discoveryKind} discovery for {type.FullName}: no public parameterless constructor.");
        }

        // Read hierarchy metadata inside the contribution's failure boundary, once per build.
        // The original object remains available to settings, search, hotkeys and MenuItem.Tag.
        private sealed record MenuContribution(Type SourceType, IMenuItem Item, ICommand Command, string TargetName,
            string? GuidId, string? OwnerGuid, int Order)
        {
            internal MenuItemScopeKey Key => new(TargetName, GuidId!);
        }

        public List<IMenuItem> GetAllMenuItemsFiltered() =>
            GetFilteredContributions(null).Select(entry => entry.Item).ToList();

        private List<MenuContribution> GetWindowSpecificItems(string targetName, Func<Type, bool>? typeFilter) =>
            GetFilteredContributions(typeFilter).Where(entry =>
                entry.TargetName == targetName || entry.TargetName == MenuItemConstants.GlobalTarget).ToList();

        private IEnumerable<MenuContribution> GetFilteredContributions(Func<Type, bool>? typeFilter)
        {
            var all = CreateAllMenuItems(typeFilter);
            var filtered = GetAllFilteredItems(all);
            return all.Where(entry => entry.GuidId == null || !filtered.Contains(entry.Key));
        }

        private List<MenuContribution> CreateAllMenuItems(Func<Type, bool>? typeFilter)
        {
            var types = EnsureTypeCaches();
            var result = new List<MenuContribution>(types.ItemTypes.Length + types.ProviderTypes.Length + types.AttributeTypes.Length + 16);

            void Add(Type source, IMenuItem item)
            {
                try
                {
                    if (item.Command is not { } command) return;
                    result.Add(new MenuContribution(source, item, command, item.TargetName, item.GuidId,
                        GetEffectiveOwnerGuid(item), GetEffectiveOrder(item)));
                }
                catch (Exception ex)
                {
                    log.Warn($"Skip menu metadata from {source.FullName}.", ex);
                }
            }

            foreach (var type in types.ItemTypes)
            {
                if (typeFilter != null && !typeFilter(type)) continue;
                try
                {
                    if (Activator.CreateInstance(type) is IMenuItem item)
                        Add(type, item);
                }
                catch (Exception ex)
                {
                    log.Warn($"Create IMenuItem failed: {type.FullName}.", ex);
                }
            }

            foreach (var type in types.ProviderTypes)
            {
                if (typeFilter != null && !typeFilter(type)) continue;
                try
                {
                    if (Activator.CreateInstance(type) is not IMenuItemProvider provider || provider.GetMenuItems() is not { } items)
                        continue;
                    int index = 0;
                    foreach (var item in items)
                    {
                        int position = index++;
                        if (item?.Header == null) continue;
                        // Stable for a fixed provider order. Dynamic providers should supply their own IDs.
                        if (string.IsNullOrWhiteSpace(item.GuidId))
                            item.GuidId = $"{type.Assembly.GetName().Name}:{type.FullName}:{position}";
                        Add(type, item);
                    }
                }
                catch (Exception ex)
                {
                    log.Warn($"Create or enumerate IMenuItemProvider failed: {type.FullName}.", ex);
                }
            }

            foreach (var type in types.AttributeTypes)
            {
                if (typeFilter != null && !typeFilter(type)) continue;
                try
                {
                    if (type.GetCustomAttribute<MenuItemAttribute>(false) is { Header: not null } attribute)
                        Add(type, new LazyMenuItemAdapter(attribute, type));
                }
                catch (Exception ex)
                {
                    log.Warn($"Read MenuItemAttribute failed: {type.FullName}.", ex);
                }
            }

            return result;
        }

        private HashSet<MenuItemScopeKey> GetAllFilteredItems(IReadOnlyCollection<MenuContribution> allMenuItems)
        {
            var result = allMenuItems
                .Where(item => item.GuidId != null
                    && (FilteredGuids.Contains(item.GuidId) || ScopedFilteredItems.Contains(item.Key)))
                .Select(item => item.Key)
                .ToHashSet();

            bool added;
            do
            {
                added = false;
                foreach (var item in allMenuItems)
                {
                    if (item.GuidId == null)
                        continue;

                    var effectiveOwner = item.OwnerGuid;
                    if (effectiveOwner != null && IsFilteredOwner(item.TargetName, effectiveOwner, result) && result.Add(item.Key))
                        added = true;
                }
            } while (added);

            return result;
        }

        private static bool IsFilteredOwner(string targetName, string ownerGuid, HashSet<MenuItemScopeKey> filteredItems)
        {
            return filteredItems.Contains(new MenuItemScopeKey(targetName, ownerGuid))
                || filteredItems.Contains(new MenuItemScopeKey(MenuItemConstants.GlobalTarget, ownerGuid));
        }

        private static MenuItemScopeKey CreateScopeKey(IMenuItem item)
        {
            return new MenuItemScopeKey(item.TargetName, item.GuidId!);
        }

        /// <summary>
        /// 获取系统中所有加载的菜单项（不应用任何过滤或隐藏规则）
        /// 主要供配置界面使用，这样即便是被隐藏的菜单也能在设置里被找回来
        /// </summary>
        public List<IMenuItem> GetAllMenuItems()
        {
            return CreateAllMenuItems(null).Select(entry => entry.Item).ToList();
        }
    }
}
