namespace Preview;

/// <summary>Small trace log at %LOCALAPPDATA%\\Preview\\diagnostics.log (last ~200 KB) for hard-to-reproduce issues.</summary>
internal static class Diagnostics
{
    private static readonly object s_lock = new();

    public static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Preview", "diagnostics.log");

    public static void Write(string message)
    {
        try
        {
            lock (s_lock)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                var info = new FileInfo(FilePath);
                if (info.Exists && info.Length > 200_000) info.Delete();
                File.AppendAllText(FilePath, $"[{DateTime.Now:HH:mm:ss.fff}] {message}\n");
            }
        }
        catch (Exception)
        {
        }
    }
}
