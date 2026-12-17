using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.Json;

namespace Navmesh.Localization;

public static class Loc
{
    public const string Auto = "auto";
    public const string En = "en";
    public const string ZhHans = "zh-Hans";
    public const string ZhHant = "zh-Hant";

    public static readonly string[] SupportedConfigValues = [Auto, En, ZhHans, ZhHant];

    private static readonly FrozenDictionary<string, string> _fallback = LoadTable(En);
    private static FrozenDictionary<string, string> _current = _fallback;

    public static string ActiveLanguage { get; private set; } = En;

    public static event Action? LanguageChanged;

    public static void Apply(string? configuredLang, string? dalamudUiLang)
    {
        var normalizedConfig = NormalizeConfigLanguage(configuredLang);
        var resolved = normalizedConfig == Auto
            ? NormalizeLangCode(dalamudUiLang)
            : normalizedConfig;

        if (resolved == ActiveLanguage && _current.Count > 0)
            return;

        ActiveLanguage = resolved;
        _current = resolved == En ? _fallback : LoadTable(resolved);
        LanguageChanged?.Invoke();
    }

    public static string T(string key) =>
        _current.TryGetValue(key, out var val) ? val
        : _fallback.TryGetValue(key, out var fb) ? fb
        : key;

    public static string Format(string key, params object[] args)
    {
        var fmt = T(key);
        try
        {
            return string.Format(CultureInfo.InvariantCulture, fmt, args);
        }
        catch (FormatException)
        {
            if (_fallback.TryGetValue(key, out var fb))
            {
                try
                {
                    return string.Format(CultureInfo.InvariantCulture, fb, args);
                }
                catch (FormatException)
                {
                }
            }
            return fmt;
        }
    }

    public static string NormalizeConfigLanguage(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return Auto;

        var trimmed = code.Trim();
        if (trimmed.Equals(Auto, StringComparison.OrdinalIgnoreCase))
            return Auto;
        if (trimmed.Equals(En, StringComparison.OrdinalIgnoreCase))
            return En;
        if (trimmed.Equals(ZhHans, StringComparison.OrdinalIgnoreCase))
            return ZhHans;
        if (trimmed.Equals(ZhHant, StringComparison.OrdinalIgnoreCase))
            return ZhHant;
        return Auto;
    }

    public static string NormalizeLangCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return En;

        var lower = code.Trim().Replace('_', '-').ToLowerInvariant();
        if (lower.StartsWith("zh-hant", StringComparison.Ordinal) || lower is "zh-tw" or "zh-hk" or "zh-mo")
            return ZhHant;
        if (lower == "zh" || lower.StartsWith("zh-hans", StringComparison.Ordinal) || lower is "zh-cn" or "zh-sg")
            return ZhHans;
        return En;
    }

    private static FrozenDictionary<string, string> LoadTable(string lang)
    {
        var asm = Assembly.GetExecutingAssembly();
        var suffix = $".Localization.{lang}.json";
        var resourceName = asm.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith(suffix, StringComparison.Ordinal));
        if (resourceName == null)
            return FrozenDictionary<string, string>.Empty;

        using var stream = asm.GetManifestResourceStream(resourceName);
        if (stream == null)
            return FrozenDictionary<string, string>.Empty;

        var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(stream);
        return dict?.ToFrozenDictionary(StringComparer.Ordinal) ?? FrozenDictionary<string, string>.Empty;
    }
}
