using System.Runtime.InteropServices;

namespace Preview.Shell;

/// <summary>
/// Copy, move, delete (to the Recycle Bin) and properties through the Windows shell, so the user
/// gets Explorer's own progress, "replace or skip" and undo behavior.
/// </summary>
public static unsafe partial class FileOperations
{
    private const uint FO_MOVE = 1, FO_COPY = 2, FO_DELETE = 3;
    private const ushort FOF_RENAMEONCOLLISION = 0x0008, FOF_ALLOWUNDO = 0x0040, FOF_WANTNUKEWARNING = 0x4000;
    private const uint SHOP_FILEPATH = 0x2;

    [StructLayout(LayoutKind.Sequential)]
    private struct SHFILEOPSTRUCTW
    {
        public nint hwnd;
        public uint wFunc;
        public char* pFrom;
        public char* pTo;
        public ushort fFlags;
        public int fAnyOperationsAborted;
        public nint hNameMappings;
        public char* lpszProgressTitle;
    }

    [LibraryImport("shell32.dll", EntryPoint = "SHFileOperationW")]
    private static partial int SHFileOperation(SHFILEOPSTRUCTW* op);

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SHObjectProperties(nint hwnd, uint shopObjectType, string pszObjectName, string? pszPropertyPage);

    public static Task<bool> CopyAsync(nint owner, IReadOnlyList<string> sources, string destination)
    {
        // Pasting into the same folder makes "이름 - 복사본" instead of asking to replace.
        bool sameFolder = sources.All(s => string.Equals(Path.GetDirectoryName(s.TrimEnd('\\')), destination.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
        return RunAsync(owner, FO_COPY, sources, destination, (ushort)(FOF_ALLOWUNDO | (sameFolder ? FOF_RENAMEONCOLLISION : 0)));
    }

    public static Task<bool> MoveAsync(nint owner, IReadOnlyList<string> sources, string destination) =>
        RunAsync(owner, FO_MOVE, sources, destination, FOF_ALLOWUNDO);

    /// <summary>To the Recycle Bin, or gone for good with <paramref name="permanent"/>. Windows asks to confirm.</summary>
    public static Task<bool> DeleteAsync(nint owner, IReadOnlyList<string> paths, bool permanent) =>
        RunAsync(owner, FO_DELETE, paths, null, permanent ? (ushort)0 : (ushort)(FOF_ALLOWUNDO | FOF_WANTNUKEWARNING));

    /// <summary>Opens Explorer's Properties window for a file or folder.</summary>
    public static void ShowProperties(nint owner, string path)
    {
        try { SHObjectProperties(owner, SHOP_FILEPATH, path, null); } catch { }
    }

    /// <summary>Runs on its own STA thread: the shell shows modal progress UI and must not block the XAML thread.</summary>
    private static Task<bool> RunAsync(nint owner, uint func, IReadOnlyList<string> from, string? to, ushort flags)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (from.Count == 0)
        {
            done.SetResult(false);
            return done.Task;
        }

        // Both lists are double-null-terminated.
        string fromList = string.Join('\0', from) + "\0\0";
        string? toList = to is null ? null : to + "\0\0";
        var thread = new Thread(() =>
        {
            try
            {
                fixed (char* pFrom = fromList)
                fixed (char* pTo = toList)
                {
                    var op = new SHFILEOPSTRUCTW { hwnd = owner, wFunc = func, pFrom = pFrom, pTo = pTo, fFlags = flags };
                    int result = SHFileOperation(&op);
                    done.SetResult(result == 0 && op.fAnyOperationsAborted == 0);
                }
            }
            catch (Exception ex)
            {
                done.SetException(ex);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return done.Task;
    }
}
