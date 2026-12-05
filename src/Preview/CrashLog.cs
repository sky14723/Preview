using System.Runtime.InteropServices;

namespace Preview;

/// <summary>Writes unexpected errors to %LOCALAPPDATA%\\Preview\\crash.log so problems can be diagnosed.</summary>
internal static partial class CrashLog
{
    public static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Preview", "crash.log");

    public static void Write(Exception? ex)
    {
        if (ex is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.AppendAllText(FilePath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {Environment.OSVersion} {RuntimeInformation.ProcessArchitecture}\n{ex}\n\n");
        }
        catch (Exception)
        {
        }
    }

    /// <summary>Tells the user and keeps the app running. Returns true when the error was handled.</summary>
    public static bool ShowAndContinue(Exception ex)
    {
        try
        {
            MessageBox(0, $"예상하지 못한 오류가 났어요. 앱은 계속 쓸 수 있어요.\n\n{ex.Message}\n\n기록: {FilePath}", AppInfo.DisplayName, 0x30);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    [LibraryImport("user32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBox(nint hWnd, string text, string caption, uint type);
}
