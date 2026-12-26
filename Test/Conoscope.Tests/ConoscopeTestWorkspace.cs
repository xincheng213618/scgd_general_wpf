using ColorVision.UI;
using Conoscope.Core;
using System.Globalization;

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
