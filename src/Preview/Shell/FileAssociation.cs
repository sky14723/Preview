using Microsoft.Win32;
using Preview.Viewer;
using Windows.System;

namespace Preview.Shell;

public sealed record FileTypeGroup(string Name, string ProgId, string Description, string[] Extensions);

/// <summary>
/// Registers Preview with Windows as a handler for the file types the user picks (per user, no admin needed),
/// so it appears in "Open with" and in Settings &gt; Default apps.
/// Windows 10/11 do not allow an app to make itself the default; the user confirms that in Settings.
/// </summary>
public static class FileAssociation
{
    private const string AppName = "Preview";
    private const string CapabilitiesKey = @"Software\Preview\Capabilities";
    private const string ClassesKey = @"Software\Classes";
    private const string ApplicationKey = @"Software\Classes\Applications\Preview.exe";
    private const string BackupKey = @"Software\Preview\AssociationBackup";
    private const string FileExtsKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts";

    public static readonly FileTypeGroup[] Groups =
    [
        new("이미지", "Preview.Image", "Preview 이미지", FolderNavigator.Extensions),
        new("PDF", "Preview.Pdf", "Preview PDF 문서", FileKinds.PdfExtensions),
        new("텍스트", "Preview.Text", "Preview 텍스트 문서", FileKinds.TextAssociationExtensions),
        new("오피스 문서", "Preview.Office", "Preview 오피스 문서",
            [".docx", ".docm", ".doc", ".dotx", ".rtf", ".pptx", ".pptm", ".ppt", ".ppsx", ".pps", ".xlsx", ".xlsm", ".xls", ".odt", ".ods", ".odp"]),
        new("한글 문서", "Preview.Hwp", "Preview 한글 문서", [".hwp", ".hwpx"]),
        new("동영상", "Preview.Video", "Preview 동영상", Media.MediaView.VideoExtensions),
        new("음악", "Preview.Audio", "Preview 음악", Media.MediaView.AudioExtensions),
        new("압축 파일", "Preview.Archive", "Preview 압축 파일", Archives.ArchiveStore.Extensions),
    ];

    private static string ExePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "Preview.exe");

    private static string OpenCommand => $"\"{ExePath}\" \"%1\"";

    public static bool IsRegistered()
    {
        using var key = Registry.CurrentUser.OpenSubKey(CapabilitiesKey);
        return key is not null;
    }

    /// <summary>Extensions currently linked to Preview.</summary>
    public static HashSet<string> GetRegisteredExtensions()
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var key = Registry.CurrentUser.OpenSubKey(CapabilitiesKey + @"\FileAssociations");
        if (key is not null)
        {
            foreach (string name in key.GetValueNames()) result.Add(name);
        }

        return result;
    }

    /// <summary>If the app was registered before and has since been moved, point the registration at the new location.</summary>
    public static void RefreshIfRegistered()
    {
        try
        {
            if (!IsRegistered()) return;
            using var cmd = Registry.CurrentUser.OpenSubKey($@"{ClassesKey}\{Groups[0].ProgId}\shell\open\command");
            if (!string.Equals(cmd?.GetValue(null) as string, OpenCommand, StringComparison.OrdinalIgnoreCase))
            {
                Apply(GetRegisteredExtensions());
            }
        }
        catch (Exception)
        {
        }
    }

    /// <summary>Links exactly the given extensions to Preview and unlinks the rest.</summary>
    public static void Apply(IReadOnlySet<string> selected)
    {
        if (selected.Count == 0)
        {
            Unregister();
            return;
        }

        using var classes = Registry.CurrentUser.CreateSubKey(ClassesKey);
        using var caps = Registry.CurrentUser.CreateSubKey(CapabilitiesKey);
        caps.SetValue("ApplicationName", AppInfo.DisplayName);
        caps.SetValue("ApplicationDescription", "이미지, PDF, 문서를 빠르게 보는 미리보기 앱");
        using var assoc = caps.CreateSubKey("FileAssociations");

        using var app = Registry.CurrentUser.CreateSubKey(ApplicationKey);
        app.SetValue("FriendlyAppName", AppInfo.DisplayName);
        using (var appCmd = app.CreateSubKey(@"shell\open\command")) appCmd.SetValue(null, OpenCommand);
        using var supported = app.CreateSubKey("SupportedTypes");

        foreach (var group in Groups)
        {
            using (var prog = classes.CreateSubKey(group.ProgId))
            {
                prog.SetValue(null, group.Description);
                using var icon = prog.CreateSubKey("DefaultIcon");
                icon.SetValue(null, $"\"{ExePath}\",0");
                using var cmd = prog.CreateSubKey(@"shell\open\command");
                cmd.SetValue(null, OpenCommand);
            }

            foreach (string ext in group.Extensions)
            {
                using var openWith = classes.CreateSubKey($@"{ext}\OpenWithProgids");
                if (selected.Contains(ext))
                {
                    openWith.SetValue(group.ProgId, Array.Empty<byte>(), RegistryValueKind.None);
                    supported.SetValue(ext, string.Empty);
                    assoc.SetValue(ext, group.ProgId);
                }
                else
                {
                    RestoreDefault(ext, group.ProgId);
                    openWith.DeleteValue(group.ProgId, throwOnMissingValue: false);
                    supported.DeleteValue(ext, throwOnMissingValue: false);
                    assoc.DeleteValue(ext, throwOnMissingValue: false);
                }
            }
        }

        using (var registered = Registry.CurrentUser.CreateSubKey(@"Software\RegisteredApplications"))
        {
            registered.SetValue(AppName, CapabilitiesKey);
        }

        Native.SHChangeNotify(Native.SHCNE_ASSOCCHANGED, 0, 0, 0);
    }

    /// <summary>Removes everything Preview registered.</summary>
    public static void Unregister()
    {
        var cu = Registry.CurrentUser;
        foreach (var group in Groups)
        {
            foreach (string ext in group.Extensions)
            {
                RestoreDefault(ext, group.ProgId);
                using var openWith = cu.OpenSubKey($@"{ClassesKey}\{ext}\OpenWithProgids", writable: true);
                openWith?.DeleteValue(group.ProgId, throwOnMissingValue: false);
            }

            cu.DeleteSubKeyTree($@"{ClassesKey}\{group.ProgId}", throwOnMissingSubKey: false);
        }

        cu.DeleteSubKeyTree(ApplicationKey, throwOnMissingSubKey: false);
        cu.DeleteSubKeyTree(CapabilitiesKey, throwOnMissingSubKey: false);
        cu.DeleteSubKeyTree(BackupKey, throwOnMissingSubKey: false);
        using (var registered = cu.OpenSubKey(@"Software\RegisteredApplications", writable: true))
        {
            registered?.DeleteValue(AppName, throwOnMissingValue: false);
        }

        Native.SHChangeNotify(Native.SHCNE_ASSOCCHANGED, 0, 0, 0);
    }

    /// <summary>
    /// Makes Preview the default for these extensions the way 7-Zip and Bandizip do: the extension's own
    /// per-user default points at Preview's type, and the old "user choice" is removed so Windows uses it.
    /// Returns the extensions that still open elsewhere (Windows protects a few, such as .pdf on newer builds).
    /// </summary>
    public static List<string> MakeDefault(IReadOnlySet<string> selected)
    {
        var cu = Registry.CurrentUser;
        using var backup = cu.CreateSubKey(BackupKey);
        foreach (var group in Groups)
        {
            foreach (string ext in group.Extensions)
            {
                if (!selected.Contains(ext)) continue;
                try
                {
                    using var extKey = cu.CreateSubKey($@"{ClassesKey}\{ext}");
                    string? old = extKey.GetValue(null) as string;
                    if (!string.Equals(old, group.ProgId, StringComparison.OrdinalIgnoreCase) && backup.GetValue(ext) is null)
                    {
                        backup.SetValue(ext, old ?? string.Empty);
                    }

                    extKey.SetValue(null, group.ProgId);
                }
                catch (Exception ex)
                {
                    Diagnostics.Write($"association {ext}: {ex.Message}");
                }

                foreach (string choice in new[] { "UserChoice", "UserChoiceLatest" })
                {
                    try
                    {
                        DeleteKeyOnly(cu, $@"{FileExtsKey}\{ext}\{choice}");
                    }
                    catch (Exception ex)
                    {
                        Diagnostics.Write($"association {ext} {choice}: {ex.Message}");
                    }
                }
            }
        }

        Native.SHChangeNotify(Native.SHCNE_ASSOCCHANGED, 0, 0, 0);
        return selected.Where(ext => !DefaultApp.For("a" + ext).IsPreview).OrderBy(ext => ext, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Deletes a key (and any child keys) asking only for delete rights. Windows denies "set value" on the
    /// UserChoice key, and DeleteSubKeyTree opens it for writing first, so it always failed there.
    /// </summary>
    private static void DeleteKeyOnly(RegistryKey root, string path)
    {
        string[] children;
        using (var key = root.OpenSubKey(path, writable: false))
        {
            if (key is null) return;
            children = key.GetSubKeyNames();
        }

        foreach (string child in children) DeleteKeyOnly(root, $@"{path}\{child}");
        root.DeleteSubKey(path, throwOnMissingSubKey: false);
    }

    /// <summary>Gives an extension back its earlier default if it still points at Preview.</summary>
    private static void RestoreDefault(string ext, string progId)
    {
        try
        {
            var cu = Registry.CurrentUser;
            using var extKey = cu.OpenSubKey($@"{ClassesKey}\{ext}", writable: true);
            if (extKey is null || !string.Equals(extKey.GetValue(null) as string, progId, StringComparison.OrdinalIgnoreCase)) return;
            using var backup = cu.OpenSubKey(BackupKey, writable: true);
            if (backup?.GetValue(ext) is string old && old.Length > 0) extKey.SetValue(null, old);
            else extKey.DeleteValue(string.Empty, throwOnMissingValue: false);
            backup?.DeleteValue(ext, throwOnMissingValue: false);
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"association restore {ext}: {ex.Message}");
        }
    }

    /// <summary>Opens Settings &gt; Default apps, on Windows 11 directly at Preview's page.</summary>
    public static async Task OpenDefaultAppsSettingsAsync()
    {
        await Launcher.LaunchUriAsync(new Uri($"ms-settings:defaultapps?registeredAppUser={AppName}"));
    }
}
