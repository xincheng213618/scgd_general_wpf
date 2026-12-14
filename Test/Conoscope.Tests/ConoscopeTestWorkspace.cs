using System.Windows.Threading;
using ColorVision.UI;
using Conoscope.Core;
using OpenCvSharp;
using System.Globalization;
using System.Reflection;

namespace Conoscope.Tests;

[CollectionDefinition("Conoscope view export", DisableParallelization = true)]
public sealed class ConoscopeViewExportCollection
{
}

// The manager is process-wide, but WPF brushes belong to the test's STA thread.
internal static class ConoscopeTestWorkspace
{
    internal static Task Run(Action check) => ConoscopeSta.Run(() =>
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("zh-CN");
        IConfigService previous = ConfigService.Instance;
        ConfigService.SetInstance(new MemoryConfig());
        try
        {
            var config = ConoscopeManager.Instance.Config;
            var profiles = config.ModelProfiles;
            var model = config.CurrentModel;
            try
            {
                config.ModelProfiles = [];
                config.CurrentModel = ConoscopeModelType.VA60;
                check();
            }
            finally
            {
                config.ModelProfiles = profiles;
                config.CurrentModel = model;
            }
        }
        finally { ConfigService.SetInstance(previous); }
    }, timeoutSeconds: 90);

    internal static Task WithImage(Action<ConoscopeView> check) => Run(() =>
    {
        using ConoscopeView view = new();
        foreach (string channel in new[] { nameof(ConoscopeDocument.X), nameof(ConoscopeDocument.Y), nameof(ConoscopeDocument.Z) })
            SetDocumentProperty(view, channel, new Mat(240, 240, MatType.CV_32FC1, Scalar.All(1)));
        view.XMat!.Set(120, 180, 2f);
        check(view);
    });

    internal static void WaitForLoad(ConoscopeView view, Action start, Action? completed = null)
    {
        var document = Document(view);
        DispatcherFrame frame = new();
        DispatcherTimer timeout = new() { Interval = TimeSpan.FromSeconds(10) };
        timeout.Tick += (_, _) => frame.Continue = false;
        EventHandler observe = (_, _) =>
        {
            if (document.IsLoading) return;
            completed?.Invoke();
            frame.Continue = false;
        };
        document.LoadStateChanged += observe;
        try
        {
            SynchronizationContext? previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(null);
            try { start(); }
            finally { SynchronizationContext.SetSynchronizationContext(previous); }
            if (!document.IsLoading) return;
            timeout.Start();
            Dispatcher.PushFrame(frame);
            Assert.False(document.IsLoading, "Conoscope view did not finish loading.");
        }
        finally
        {
            timeout.Stop();
            document.LoadStateChanged -= observe;
        }
    }

    internal static ConoscopeDocument Document(ConoscopeView view) =>
        (ConoscopeDocument)typeof(ConoscopeView).GetField("document", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(view)!;

    internal static void SetDocumentProperty(ConoscopeView view, string name, object value) =>
        typeof(ConoscopeDocument).GetProperty(name)!.SetValue(Document(view), value);

    private sealed class MemoryConfig : IConfigService
    {
        private readonly Dictionary<Type, IConfig> values = new();
        public IConfig GetRequiredService(Type type)
        {
            if (!values.TryGetValue(type, out IConfig? value))
                values[type] = value = (IConfig)Activator.CreateInstance(type)!;
            return value;
        }
        public T GetRequiredService<T>() where T : IConfig => (T)GetRequiredService(typeof(T));
        public void SaveConfigs() { }
        public void LoadConfigs() { }
        public void Save<T>() where T : IConfig { }
    }
}
