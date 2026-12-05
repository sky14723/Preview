using System.Globalization;

namespace Preview;

/// <summary>Names shown to the user, picked from the Windows display language.</summary>
internal static class AppInfo
{
    /// <summary>Window title and the name shown in Windows' default-app settings.</summary>
    public static string DisplayName { get; } = GetDisplayName(CultureInfo.CurrentUICulture);

    private static string GetDisplayName(CultureInfo culture)
    {
        string name = culture.Name;
        switch (culture.TwoLetterISOLanguageName)
        {
            case "ko": return "미리보기";
            case "ja": return "プレビュー";
            case "zh": return name is "zh-TW" or "zh-HK" or "zh-MO" || name.StartsWith("zh-Hant") ? "預覽" : "预览";
            case "de": return "Vorschau";
            case "fr": return "Aperçu";
            case "es": return "Vista previa";
            default: return "Preview";
        }
    }

    /// <summary>Full path of the window icon shipped next to the exe.</summary>
    public static string IconPath => Icon("Preview");

    /// <summary>Preview (file list), Viewer (image/document/media windows) or Archive (archive list).</summary>
    public static string Icon(string name) => System.IO.Path.Combine(System.AppContext.BaseDirectory, "Assets", name + ".ico");
}
