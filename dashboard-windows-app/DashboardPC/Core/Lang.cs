using System.Globalization;
using System.Text.Json;

namespace DashboardPC.Core;

/// <summary>
/// Langues : le texte français sert de clé ; les traductions anglaises et allemandes sont dans
/// Lang/en.json et Lang/de.json (intégrés au programme). Un texte sans traduction reste en français.
/// </summary>
public static class L
{
    public static readonly (string Code, string Name)[] Languages = [("fr", "Français"), ("en", "English"), ("de", "Deutsch")];
    public static string Code { get; private set; } = "fr";
    public static CultureInfo Culture { get; private set; } = CultureInfo.GetCultureInfo("fr-FR");
    private static Dictionary<string, string> _dict = new();

    public static void Init(string? code)
    {
        code = (code ?? CultureInfo.CurrentUICulture.TwoLetterISOLanguageName).ToLowerInvariant();
        if (!Languages.Any(l => l.Code == code)) code = "en";
        Code = code;
        Culture = CultureInfo.GetCultureInfo(code switch { "de" => "de-DE", "en" => "en-GB", _ => "fr-FR" });
        CultureInfo.DefaultThreadCurrentCulture = Culture; CultureInfo.DefaultThreadCurrentUICulture = Culture;
        CultureInfo.CurrentCulture = Culture; CultureInfo.CurrentUICulture = Culture;
        _dict = Load(code);
    }

    public static Dictionary<string, string> Load(string code)
    {
        if (code == "fr") return new();
        using var s = typeof(L).Assembly.GetManifestResourceStream($"Lang.{code}.json");
        if (s == null) return new();
        return JsonSerializer.Deserialize<Dictionary<string, string>>(s) ?? new();
    }

    /// <summary>Traduit un texte fixe.</summary>
    public static string T(string fr) => _dict.TryGetValue(fr, out var t) && t != "" ? t : fr;

    /// <summary>Traduit un modèle avec valeurs ({0}, {1:0}...) et le remplit selon la langue (nombres, dates).</summary>
    public static string F(string fr, params object?[] args)
    {
        try { return string.Format(Culture, T(fr), args); }
        catch (FormatException) { return string.Format(Culture, fr, args); }
    }
}
