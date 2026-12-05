using System.Diagnostics;
using System.IO.Compression;

namespace Preview.Updater;

/// <summary>
/// PreviewUpdater.exe --zip &lt;update.zip&gt; --dir &lt;install folder&gt; [--wait &lt;pid&gt;] [--restart]
///
/// Preview downloads and checks the update, copies this exe to %TEMP% and starts it there, then exits.
/// The updater closes every Preview process running from the install folder (list windows, viewer
/// windows, the crash watchdog), replaces the files from the zip, and starts Preview again.
/// If anything fails, the old files are put back.
/// </summary>
internal static class Program
{
    private const string Title = "Preview 업데이트";
    private const string BackupFolderName = ".update-backup";

    [STAThread]
    private static int Main(string[] args)
    {
        string? zip = null, dir = null;
        int waitPid = 0;
        bool restart = false;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--zip" when i + 1 < args.Length: zip = args[++i]; break;
                case "--dir" when i + 1 < args.Length: dir = args[++i]; break;
                case "--wait" when i + 1 < args.Length: int.TryParse(args[++i], out waitPid); break;
                case "--restart": restart = true; break;
            }
        }

        if (zip is null || dir is null || !File.Exists(zip) || !Directory.Exists(dir))
        {
            Show("업데이트 파일이나 설치 폴더를 찾을 수 없어요.", error: true);
            return 2;
        }

        dir = Path.GetFullPath(dir);
        try
        {
            WaitFor(waitPid);
            CloseRunningPreview(dir);
            Apply(zip, dir);
        }
        catch (Exception ex)
        {
            Show($"업데이트하지 못했어요. 이전 버전을 그대로 쓸 수 있어요.\n\n{ex.Message}", error: true);
            if (restart) StartPreview(dir);
            return 1;
        }

        TryDelete(zip);
        if (restart) StartPreview(dir);
        return 0;
    }

    private static void WaitFor(int pid)
    {
        if (pid <= 0) return;
        try
        {
            using var p = Process.GetProcessById(pid);
            p.WaitForExit(15000);
        }
        catch (ArgumentException)
        {
            // Already gone.
        }
    }

    /// <summary>Ends every Preview.exe started from <paramref name="dir"/>. Their crash markers are removed
    /// first, so neither the watchdog nor the next start reports these closes as crashes.</summary>
    private static void CloseRunningPreview(string dir)
    {
        string sessions = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Preview", "sessions");
        string exe = Path.Combine(dir, "Preview.exe");
        for (int round = 0; round < 3; round++)
        {
            var running = new List<Process>();
            foreach (var p in Process.GetProcessesByName("Preview"))
            {
                string? path = null;
                try { path = p.MainModule?.FileName; } catch { }
                if (path is not null && string.Equals(Path.GetFullPath(path), exe, StringComparison.OrdinalIgnoreCase)) running.Add(p);
                else p.Dispose();
            }

            if (running.Count == 0) return;
            foreach (var p in running)
            {
                TryDelete(Path.Combine(sessions, $"{p.Id}.run"));
                TryDelete(Path.Combine(sessions, $"{p.Id}.args"));
            }

            foreach (var p in running)
            {
                try { p.Kill(entireProcessTree: true); } catch { }
            }

            foreach (var p in running)
            {
                try { p.WaitForExit(5000); } catch { }
                p.Dispose();
            }
        }
    }

    private static void Apply(string zipPath, string dir)
    {
        string root = dir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string backup = Path.Combine(dir, BackupFolderName);
        if (Directory.Exists(backup)) Directory.Delete(backup, recursive: true);

        using var zip = ZipFile.OpenRead(zipPath);
        var files = zip.Entries.Where(e => !string.IsNullOrEmpty(e.Name)).ToList();
        if (!files.Any(e => string.Equals(e.FullName, "Preview.exe", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException("업데이트 파일에 Preview.exe가 없어요.");
        }

        var moved = new List<(string Target, string Saved)>();
        var written = new List<string>();
        try
        {
            foreach (var entry in files)
            {
                string target = Path.GetFullPath(Path.Combine(dir, entry.FullName));
                if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue; // "../" tricks
                if (target.StartsWith(Path.Combine(dir, BackupFolderName), StringComparison.OrdinalIgnoreCase)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);

                if (File.Exists(target))
                {
                    string saved = Path.Combine(backup, Path.GetRelativePath(dir, target));
                    Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
                    Retry(() => File.Move(target, saved));
                    moved.Add((target, saved));
                }

                written.Add(target);
                Retry(() => entry.ExtractToFile(target, overwrite: true));
                File.SetLastWriteTime(target, entry.LastWriteTime.LocalDateTime);
            }
        }
        catch
        {
            // Put the old version back exactly as it was.
            foreach (var path in written) TryDelete(path);
            foreach (var (target, saved) in moved)
            {
                try { File.Move(saved, target, overwrite: true); } catch { }
            }

            throw;
        }

        try { Directory.Delete(backup, recursive: true); } catch { }
    }

    /// <summary>Antivirus scanners and Explorer thumbnails can hold a file for a moment.</summary>
    private static void Retry(Action action)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (IOException) when (attempt < 40)
            {
                Thread.Sleep(250);
            }
            catch (UnauthorizedAccessException) when (attempt < 8)
            {
                Thread.Sleep(250);
            }
        }
    }

    private static void StartPreview(string dir)
    {
        try
        {
            Process.Start(new ProcessStartInfo(Path.Combine(dir, "Preview.exe")) { UseShellExecute = false, WorkingDirectory = dir })?.Dispose();
        }
        catch (Exception ex)
        {
            Show($"Preview를 다시 시작하지 못했어요.\n{ex.Message}", error: true);
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void Show(string text, bool error)
    {
        int split = text.IndexOf("\n\n", StringComparison.Ordinal);
        string headline = split > 0 ? text[..split] : text;
        string body = split > 0 ? text[(split + 2)..] : string.Empty;
        Preview.ErrorDialog.Show(
            Title,
            headline,
            body,
            [new Preview.ErrorDialog.Choice(1, "확인")],
            cancelId: 1,
            kind: error ? Preview.ErrorDialog.Kind.Error : Preview.ErrorDialog.Kind.Information,
            topmost: true);
    }
}
