namespace GHelper.Linux.I18n.HelpText;

/// <summary>
/// Hover help text per language, by the codes of Labels.LanguageLoaders.
/// A text that a language does not have falls back to English.
/// </summary>
internal static class Help
{
    private static readonly Dictionary<string, (string Toggle, Func<Dictionary<string, string>> Tips)> ByCode = new()
    {
        { "en",    (English.ToggleLabel, () => English.Tips) },
    };

    internal static string Toggle(string lang)
        => ByCode.TryGetValue(lang, out var l) ? l.Toggle : English.ToggleLabel;

    internal static string? Get(string lang, string key)
        => ByCode.TryGetValue(lang, out var l) && l.Tips().TryGetValue(key, out var text)
            ? text
            : English.Tips.GetValueOrDefault(key);
}
