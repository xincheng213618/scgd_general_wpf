using ColorVision.UI.Menus;
using log4net;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;

namespace ColorVision.UI;

/// <summary>Providers live for the module lifetime. Each WPF host owns its own controls and metadata.</summary>
public class StatusBarManager
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(StatusBarManager));
    private static readonly Lazy<StatusBarManager> Instance = new(() => new(AssemblyHandler.Instance));
    public static StatusBarManager GetInstance() => Instance.Value;

    private sealed class Host
    {
        public Window? Owner { get; set; }
        public Dictionary<IStatusBarProvider, StatusBarMeta[]> Items { get; } = new(ReferenceEqualityComparer.Instance);
        public StatusBarMeta[] DocumentItems { get; set; } = [];
    }

    private readonly AssemblyHandler _assemblies;
    private readonly ConditionalWeakTable<StatusBarControl, Host> _controls = new();
    private readonly List<IStatusBarProvider> _providers = new();
    private readonly List<StatusBarMeta> _manualItems = new();
    private long _providerVersion = -1;
    private IActiveDocumentStatusProvider? _currentDocumentProvider;

    internal StatusBarManager(AssemblyHandler assemblies) => _assemblies = assemblies;
    internal int HostCount => _controls.Count();

    /// <summary>Attach a status bar to the given grid. Target names filter contributions, not window instances.</summary>
    public StatusBarControl Init(Grid container, string targetName)
    {
        foreach (var previous in container.Children.OfType<StatusBarControl>())
        {
            previous.Loaded -= OnLoaded;
            previous.Unloaded -= OnUnloaded;
            Detach(previous);
        }

        container.Children.Clear();
        var control = new StatusBarControl { TargetName = targetName };
        control.Loaded += OnLoaded;
        control.Unloaded += OnUnloaded;
        container.Children.Add(control);
        Attach(control);
        return control;
    }

    private void OnLoaded(object sender, RoutedEventArgs e) => Attach((StatusBarControl)sender);
    private void OnUnloaded(object sender, RoutedEventArgs e) => Detach((StatusBarControl)sender);

    private void Attach(StatusBarControl control)
    {
        bool added = !_controls.TryGetValue(control, out var host);
        if (host == null) _controls.Add(control, host = new Host());
        if (host.Owner == null && Window.GetWindow(control) is { } owner)
        {
            host.Owner = owner;
            owner.Closed -= OnWindowClosed;
            owner.Closed += OnWindowClosed;
        }

        if (_providerVersion != _assemblies.DiscoveryVersion)
            RefreshHosts();
        else if (added)
            RefreshControl(control, host);
    }

    private void Detach(StatusBarControl control)
    {
        if (!_controls.TryGetValue(control, out var host)) return;
        _controls.Remove(control);
        if (host.Owner is { } owner && !_controls.Any(pair => pair.Value.Owner == owner))
            owner.Closed -= OnWindowClosed;
        control.LoadItems([]);
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        foreach (var (control, host) in _controls.ToArray())
            if (host.Owner == sender) Detach(control);
    }

    public void OnActiveDocumentChanged(object? activeContent)
    {
        if (_currentDocumentProvider != null)
            _currentDocumentProvider.StatusBarItemsChanged -= OnCurrentProviderItemsChanged;
        _currentDocumentProvider = activeContent as IActiveDocumentStatusProvider;
        if (_currentDocumentProvider != null)
            _currentDocumentProvider.StatusBarItemsChanged += OnCurrentProviderItemsChanged;
        RefreshDocument();
    }

    private void OnCurrentProviderItemsChanged(object? sender, EventArgs e) => RunOnUiThread(() =>
    {
        if (ReferenceEquals(sender, _currentDocumentProvider)) RefreshDocument();
    });

    private void RefreshDocument()
    {
        foreach (var (control, host) in _controls.ToArray())
        {
            foreach (var item in host.DocumentItems) control.RemoveContribution(item);
            host.DocumentItems = ReadDocumentItems(control);
            foreach (var item in host.DocumentItems) control.AddStatusBarItem(item);
        }
    }

    private StatusBarMeta[] ReadDocumentItems(StatusBarControl control)
    {
        var document = _currentDocumentProvider;
        if (document == null) return [];
        return ReadItems(control, document, document.GetActiveStatusBarItems) ?? [];
    }

    public void AddItem(StatusBarMeta item)
    {
        _manualItems.Add(item);
        foreach (var (control, _) in _controls.ToArray())
            if (Matches(control, item)) control.AddStatusBarItem(item);
    }

    public void RemoveItem(string id)
    {
        _manualItems.RemoveAll(item => (item.Id ?? item.Name) == id);
        foreach (var (control, _) in _controls.ToArray())
            control.RemoveStatusBarItem(id);
    }

    public void RefreshAll()
    {
        _manualItems.Clear();
        RefreshHosts();
    }

    private void RefreshHosts()
    {
        SynchronizeProviders();
        foreach (var (control, host) in _controls.ToArray())
            RefreshControl(control, host);
    }

    private void SynchronizeProviders()
    {
        long version = _assemblies.DiscoveryVersion;
        if (_providerVersion == version) return;

        var previous = _providers.ToDictionary(provider => provider.GetType());
        var current = new List<IStatusBarProvider>();
        foreach (Type type in _assemblies.GetImplementationTypes(typeof(IStatusBarProvider)).Distinct())
        {
            if (previous.Remove(type, out var existing))
            {
                current.Add(existing);
                continue;
            }

            try
            {
                if (type.GetConstructor(Type.EmptyTypes) == null) continue;
                var provider = (IStatusBarProvider)Activator.CreateInstance(type)!;
                if (provider is IStatusBarProviderUpdatable updatable)
                    updatable.StatusBarItemsChanged += OnProviderItemsChanged;
                current.Add(provider);
            }
            catch (Exception ex) { Log.Error($"Cannot initialize status provider '{type.FullName}'.", ex); }
        }

        _providers.Clear();
        _providers.AddRange(current);
        _providerVersion = version;
        foreach (var removed in previous.Values)
        {
            try
            {
                if (removed is IStatusBarProviderUpdatable updatable)
                    updatable.StatusBarItemsChanged -= OnProviderItemsChanged;
                (removed as IDisposable)?.Dispose();
            }
            catch (Exception ex) { Log.Warn($"Cannot detach status provider '{removed.GetType().FullName}'.", ex); }
        }
    }

    private void OnProviderItemsChanged(object? sender, EventArgs e)
    {
        if (sender is not IStatusBarProvider provider) return;
        RunOnUiThread(() =>
        {
            if (!_providers.Any(current => ReferenceEquals(current, provider))) return;
            foreach (var (control, host) in _controls.ToArray())
            {
                var next = ReadItems(control, provider, provider.GetStatusBarIconMetadata);
                if (next == null) continue;
                if (host.Items.TryGetValue(provider, out var old))
                    foreach (var item in old) control.RemoveContribution(item);
                host.Items[provider] = next;
                foreach (var item in next) control.AddStatusBarItem(item);
            }
        });
    }

    private static void RunOnUiThread(Action update)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.HasShutdownStarted) return;
        if (dispatcher.CheckAccess()) update();
        else _ = dispatcher.InvokeAsync(update);
    }

    private static bool Matches(StatusBarControl control, StatusBarMeta item) =>
        item.TargetName == MenuItemConstants.GlobalTarget || item.TargetName == control.TargetName;

    private static StatusBarMeta[]? ReadItems(StatusBarControl control, object source, Func<IEnumerable<StatusBarMeta>> read)
    {
        try { return read()?.Where(item => item != null && Matches(control, item)).ToArray() ?? []; }
        catch (Exception ex)
        {
            Log.Warn($"Cannot read status items from '{source.GetType().FullName}' for '{control.TargetName}'.", ex);
            return null;
        }
    }

    private void RefreshControl(StatusBarControl control, Host host)
    {
        // Metadata can contain UIElement icons. Do not attach the same visual to multiple hosts
        // or retain a closed window through an icon cached by the singleton.
        host.Items.Clear();
        foreach (var provider in _providers)
            host.Items[provider] = ReadItems(control, provider, provider.GetStatusBarIconMetadata) ?? [];
        host.DocumentItems = ReadDocumentItems(control);
        control.LoadItems(host.Items.Values.SelectMany(items => items)
            .Concat(_manualItems.Where(item => Matches(control, item))).Concat(host.DocumentItems));
    }
}
