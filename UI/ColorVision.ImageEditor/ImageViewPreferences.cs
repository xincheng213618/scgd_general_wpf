using ColorVision.UI;
using log4net;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows.Threading;

namespace ColorVision.ImageEditor;

/// <summary>Image tool preferences. Use notifying properties and replace collection values when editing them.</summary>
public sealed class ImageViewPreferences
{
    private const string Section = "ImageEditor.Preferences";
    private static readonly ILog Log = LogManager.GetLogger(typeof(ImageViewPreferences));
    private static readonly System.Threading.Lock Sync = new();
    private static Store? _store;
    private static Store Current
    {
        get
        {
            lock (Sync)
                return _store?.Revision == ConfigService.Revision ? _store : _store = new Store();
        }
    }

    private readonly Dictionary<Type, INotifyPropertyChanged> _local = [];
    private Store? _owner;
    private string? _code;

    internal ImageViewPreferences() { }

    public T Global<T>() where T : class, INotifyPropertyChanged, new() => GetGlobal<T>();

    /// <summary>Use the same preferences in manual commands that do not own an ImageView.</summary>
    public static T GetGlobal<T>() where T : class, INotifyPropertyChanged, new() =>
        (T)Current.Get<T>(null).Value;

    /// <summary>Named views share a profile. Unnamed views keep a private copy for their lifetime.</summary>
    public T Profile<T>() where T : class, INotifyPropertyChanged, new()
    {
        if (_owner != Current) Rebind(_code);
        if (_local.TryGetValue(typeof(T), out var existing)) return (T)existing;

        T value;
        if (_code == null)
            value = Read<T>(Snapshot(Global<T>()));
        else
        {
            var item = _owner!.Get<T>(_code);
            item.Users++;
            value = (T)item.Value;
        }
        _local.Add(typeof(T), value);
        return value;
    }

    public void ResetProfile<T>() where T : class, INotifyPropertyChanged, new()
    {
        T target = Profile<T>();
        Populate(target, Global<T>());
        if (_code != null) _owner!.Reset<T>(_code);
    }

    public void SetAsDefault<T>() where T : class, INotifyPropertyChanged, new()
    {
        Populate(Global<T>(), Profile<T>());
        Flush();
    }

    public static void ResetGlobal<T>() where T : class, INotifyPropertyChanged, new()
    {
        Populate(GetGlobal<T>(), new T());
        Current.Reset<T>(null);
    }

    private static void Populate(object target, object source)
    {
        using var reader = Snapshot(source).CreateReader();
        new JsonSerializer { ObjectCreationHandling = ObjectCreationHandling.Replace }.Populate(reader, target);
    }

    private static JObject Snapshot(object value) => JObject.FromObject(value);
    private static T Read<T>(JObject source) where T : class, new() =>
        source.ToObject<T>(new JsonSerializer { ObjectCreationHandling = ObjectCreationHandling.Replace }) ?? new T();

    /// <summary>Commit pending changes immediately on explicit save. Automatic saves are coalesced.</summary>
    public static void Flush() => Current.Flush();

    internal void Rebind(string? code)
    {
        Release();
        _code = code;
        _owner = Current;
    }

    internal void Release()
    {
        if (_owner != null)
        {
            _owner.TryFlush();
            if (_code != null)
                foreach (var type in _local.Keys) _owner.Release(_code, type);
        }
        _local.Clear();
        _owner = null;
    }

    private sealed class Entry(Store owner, INotifyPropertyChanged value, string? code, string key)
    {
        public readonly INotifyPropertyChanged Value = value;
        public readonly string? Code = code;
        public readonly string Key = key;
        public JObject Baseline = Snapshot(value);
        public int Users;
        public bool Remove;
        public void Changed(object? sender, PropertyChangedEventArgs args) => owner.Queue(this, remove: false);
    }

    // Only this section is owned by the editor. Merge changed entries with the latest file under the host's lock.
    private sealed class Store
    {
        internal readonly long Revision = ConfigService.Revision;
        private readonly ConfigHandler? _handler = ConfigService.Instance as ConfigHandler;
        private readonly Dictionary<(string?, Type), Entry> _items = [];
        private readonly HashSet<Entry> _pending = [];
        private JObject? _section;
        private DispatcherTimer? _timer;

        public Entry Get<T>(string? code) where T : class, INotifyPropertyChanged, new()
        {
            // File decoders can resolve global display settings from a worker while a view is opening.
            lock (Sync) return GetOrCreate<T>(code);
        }

        private Entry GetOrCreate<T>(string? code) where T : class, INotifyPropertyChanged, new()
        {
            if (_items.TryGetValue((code, typeof(T)), out var found)) return found;
            string key = ConfigSectionNames.GetSectionName(typeof(T));
            T? value = null;
            try
            {
                _section ??= (JObject?)_handler?.ReadOwnedSection(Section)?.DeepClone() ?? new JObject();
                if (Find(_section, code)?[key] is JObject data) value = Read<T>(data);
            }
            catch (Exception error)
            {
                Log.Warn($"Cannot read image preference {key}.", error);
            }
            value ??= code == null ? new T() : Read<T>(Snapshot(GetOrCreate<T>(null).Value));
            var entry = new Entry(this, value, code, key);
            _items.Add((code, typeof(T)), entry);
            value.PropertyChanged += entry.Changed;
            return entry;
        }

        public void Release(string code, Type type)
        {
            lock (Sync)
            {
                var entry = _items[(code, type)];
                if (--entry.Users == 0 && !_pending.Contains(entry)) Remove(entry);
            }
        }

        private void Remove(Entry entry)
        {
            entry.Value.PropertyChanged -= entry.Changed;
            _items.Remove((entry.Code, entry.Value.GetType()));
        }

        public void Reset<T>(string? code) where T : class, INotifyPropertyChanged, new()
            => Queue(Get<T>(code), remove: true);

        internal void Queue(Entry entry, bool remove)
        {
            if (_handler == null || Revision != ConfigService.Revision) return;
            entry.Remove = remove;
            _pending.Add(entry);
            if (_timer == null)
            {
                _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(300) };
                _timer.Tick += SavePending;
                _timer.Dispatcher.ShutdownStarted += SavePending;
            }
            _timer.Stop();
            _timer.Start();
        }

        private void SavePending(object? sender, EventArgs args) => TryFlush();

        internal void TryFlush()
        {
            try { Flush(); }
            catch (Exception error) { Log.Error("Image preferences are pending. Saving failed.", error); }
        }

        internal void Flush()
        {
            lock (Sync) SaveChanges();
        }

        private void SaveChanges()
        {
            if (_timer != null)
            {
                _timer.Stop();
                _timer.Dispatcher.ShutdownStarted -= SavePending;
                _timer = null;
            }
            if (_handler == null || Revision != ConfigService.Revision || _pending.Count == 0) return;
            var changes = _pending.Select(item => (Item: item, Data: Snapshot(item.Value))).ToArray();
            if (changes.Any(c => c.Item.Remove || !JToken.DeepEquals(c.Item.Baseline, c.Data)))
            {
                JObject? updated = null;
                if (!_handler.TryUpdateOwnedSection(Section, section =>
                {
                    bool changed = false;
                    foreach (var (item, data) in changes)
                    {
                        if (item.Remove)
                            changed |= Find(section, item.Code)?.Remove(item.Key) == true;
                        else if (!JToken.DeepEquals(item.Baseline, data))
                        {
                            var target = item.Code == null ? Child(section, "Global") : Child(Child(section, "Profiles"), item.Code);
                            target[item.Key] = data.DeepClone();
                            changed = true;
                        }
                    }
                    updated = (JObject)section.DeepClone();
                    return changed;
                }, out string error)) throw new IOException(error);
                _section = updated;
            }
            foreach (var (entry, data) in changes)
            {
                entry.Baseline = data;
                entry.Remove = false;
                _pending.Remove(entry);
                if (entry.Code != null && entry.Users == 0) Remove(entry);
            }
        }

        private static JObject? Find(JObject section, string? code) => code == null
            ? section["Global"] as JObject : (section["Profiles"] as JObject)?[code] as JObject;

        private static JObject Child(JObject parent, string name)
        {
            if (parent[name] is JObject child) return child;
            if (parent.ContainsKey(name)) throw new JsonSerializationException($"Invalid image preference group {name}.");
            var created = new JObject();
            parent.Add(name, created);
            return created;
        }
    }
}
