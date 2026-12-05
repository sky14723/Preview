using Microsoft.Win32;
using Preview.Viewer;
using Windows.System;

namespace Preview.Shell;

/// <summary>
/// Registers Preview with Windows as a handler for its file types (per user, no admin needed),
/// so it appears in "Open with" and in Settings > Default apps.
/// Windows 10/11 do not allow an app to make itself the default; the user confirms that in Settings.
/// </summary>
public static class FileAssociation
{
    private const string AppName = "Preview";
    private const string ImageProgId = "Preview.Image";

    private static readonly (string ProgId, string Description, string[] Extensions)[] s_types =
    [
        (ImageProgId, "Preview 이미지", FolderNavigator.Extensions),
        ("Preview.Pdf", "Preview PDF 문서", FileKinds.PdfExtensions),
        ("Preview.Text", "Preview 텍스트 문서", FileKinds.TextAssociationExtensions),
        ("Preview.Document", "Preview 문서", Documents.DocumentView.Extensions),
    ];
    private const string CapabilitiesKey = @"Software\Preview\Capabilities";

    private static string ExePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "Preview.exe");

    private static string OpenCommand => $"\"{ExePath}\" \"%1\"";

    public static bool IsRegistered()
    {
        using var key = Registry.CurrentUser.OpenSubKey(CapabilitiesKey);
        return key is not null;
    }

    /// <summary>If the app was registered before and has since been moved, point the registration at the new location.</summary>
    public static void RefreshIfRegistered()
    {
        try
        {
            if (!IsRegistered()) return;
            using var cmd = Registry.CurrentUser.OpenSubKey($@"Software\Classes\{ImageProgId}\shell\open\command");
            if (!string.Equals(cmd?.GetValue(null) as string, OpenCommand, StringComparison.OrdinalIgnoreCase))
            {
                Register();
            }
        }
        catch (Exception)
        {
        }
    }

    public static void Register()
    {
        using var classes = Registry.CurrentUser.CreateSubKey(@"Software\Classes");
        using var caps = Registry.CurrentUser.CreateSubKey(CapabilitiesKey);
        caps.SetValue("ApplicationName", AppName);
        caps.SetValue("ApplicationDescription", "이미지, PDF, 문서를 빠르게 보는 미리보기 앱");
        using var assoc = caps.CreateSubKey("FileAssociations");

        using var app = classes.CreateSubKey(@"Applications\Preview.exe");
        app.SetValue("FriendlyAppName", AppName);
        using (var appCmd = app.CreateSubKey(@"shell\open\command")) appCmd.SetValue(null, OpenCommand);
        using var supported = app.CreateSubKey("SupportedTypes");

        foreach (var (progId, description, extensions) in s_types)
        {
            using (var prog = classes.CreateSubKey(progId))
            {
                prog.SetValue(null, description);
                using var icon = prog.CreateSubKey("DefaultIcon");
                icon.SetValue(null, $"\"{ExePath}\",0");
                using var cmd = prog.CreateSubKey(@"shell\open\command");
                cmd.SetValue(null, OpenCommand);
            }

            foreach (string ext in extensions)
            {
                using var openWith = classes.CreateSubKey($@"{ext}\OpenWithProgids");
                openWith.SetValue(progId, Array.Empty<byte>(), RegistryValueKind.None);
                supported.SetValue(ext, string.Empty);
                assoc.SetValue(ext, progId);
            }
        }

        using (var registered = Registry.CurrentUser.CreateSubKey(@"Software\RegisteredApplications"))
        {
            registered.SetValue(AppName, CapabilitiesKey);
        }

        Native.SHChangeNotify(Native.SHCNE_ASSOCCHANGED, 0, 0, 0);
    }

    /// <summary>Opens Settings > Default apps, on Windows 11 directly at Preview's page.</summary>
    public static async Task OpenDefaultAppsSettingsAsync()
    {
        await Launcher.LaunchUriAsync(new Uri($"ms-settings:defaultapps?registeredAppUser={AppName}"));
    }
}
