using ColorVision.UI;
using Conoscope.Core;
using log4net;
using System;

namespace Conoscope.ApplicationServices;

// The legacy IConfigService.Save method returns void, including on write failure.
internal static class ConoscopeConfigPersistence
{
    private static readonly ILog log = LogManager.GetLogger(typeof(ConoscopeConfigPersistence));

    internal static ConfigSavePublicationStatus SaveAndApply(IConfigService service, ConoscopeConfig candidate, Action publish, out string error)
    {
        if (service is ConfigHandler handler)
            return handler.TrySaveAndPublish(candidate, publish, out error);

        error = Properties.Resources.ConfigHostCannotPersist;
        return ConfigSavePublicationStatus.NotPersisted;
    }

    internal static void SaveCurrent<T>(IConfigService service) where T : IConfig
    {
        if (service is not ConfigHandler handler)
            throw new InvalidOperationException(Properties.Resources.ConfigHostCannotPersist);

        if (!handler.TrySave(handler.GetRequiredService<T>(), out string error))
            throw new InvalidOperationException(CompositeFormatCache.Format(Properties.Resources.ConfigSectionSaveFailed, typeof(T).Name, error));
    }

    // Automatic preference persistence must not abort rendering or an export.
    internal static void SavePreferences()
    {
        try { SaveCurrent<ConoscopeConfig>(ConfigService.Instance); }
        catch (Exception ex) { log.Warn("保存 Conoscope 偏好设置失败", ex); }
    }
}
