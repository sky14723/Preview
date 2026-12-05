using Microsoft.Win32;

namespace Preview.Browser;

/// <summary>Recently opened files and favorite folders, kept in the registry (shared by all windows).</summary>
public static class RecentFiles
{
    private const string Key = @"Software\Preview\Browser";
    private const int MaxRecent = 25;

    public static void Add(string path)
    {
        try
        {
            var list = Read("Recent");
            list.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
            list.Insert(0, path);
            if (list.Count > MaxRecent) list.RemoveRange(MaxRecent, list.Count - MaxRecent);
            Write("Recent", list);
        }
        catch
        {
        }
    }

    public static List<string> Recent() => Read("Recent").Where(File.Exists).ToList();

    public static void ClearRecent() => Write("Recent", []);

    public static List<string> Favorites() => Read("Favorites");

    public static bool IsFavorite(string folder) =>
        Read("Favorites").Any(p => string.Equals(p.TrimEnd('\\'), folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));

    public static void SetFavorite(string folder, bool on)
    {
        var list = Read("Favorites");
        list.RemoveAll(p => string.Equals(p.TrimEnd('\\'), folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
        if (on) list.Add(folder);
        Write("Favorites", list);
    }

    private static List<string> Read(string name)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(Key);
            return key?.GetValue(name) is string[] values ? values.Where(v => v.Length > 0).ToList() : [];
        }
        catch
        {
            return [];
        }
    }

    private static void Write(string name, List<string> values)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(Key);
            key.SetValue(name, values.ToArray(), RegistryValueKind.MultiString);
        }
        catch
        {
        }
    }
}
