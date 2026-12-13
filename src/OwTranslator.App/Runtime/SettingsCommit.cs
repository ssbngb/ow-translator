using OwTranslator.Core.Models;
using OwTranslator.Core.Storage;
using OwTranslator.Core.Translation;

namespace OwTranslator.App.Runtime;

internal static class SettingsCommit
{
    internal static AppConfig Save(ConfigStore store, AppConfig draft)
    {
        var next = ConfigStore.NormalizeAnchors(draft);
        ValidateConfig(next);
        store.Save(next);
        return next;
    }

    internal static void ValidateConfig(AppConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(config.Filters);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(config.MaxVisibleLines);
        if (config.OcrLanguagePriority.IsDefault) throw new ArgumentException("Missing OCR language priority.");
        PolicyGate.ValidateConfiguration(config);
    }
}
