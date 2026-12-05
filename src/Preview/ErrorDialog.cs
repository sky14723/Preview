using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Preview;

/// <summary>
/// The standard Windows error window (Task Dialog): big icon, a headline, the explanation, buttons,
/// a "자세히 보기" section with the technical details, and a link to the log. Needs no UI framework,
/// so the crash watchdog and the updater use it too. Falls back to a plain message box if needed.
/// </summary>
internal static unsafe partial class ErrorDialog
{
    public enum Kind { Error, Warning, Information }

    public readonly record struct Choice(int Id, string Text, string? Note = null);

    private const int TDF_ENABLE_HYPERLINKS = 0x0001;
    private const int TDF_ALLOW_DIALOG_CANCELLATION = 0x0008;
    private const int TDF_USE_HICON_MAIN = 0x0002;
    private const int TDF_USE_COMMAND_LINKS = 0x0010;
    private const int TDF_EXPAND_FOOTER_AREA = 0x0040;
    private const int TDF_POSITION_RELATIVE_TO_WINDOW = 0x1000;
    private const int TDN_CREATED = 0;
    private const int TDN_BUTTON_CLICKED = 2;
    private const int TDN_HYPERLINK_CLICKED = 3;
    private const int OpenLogId = 900;

    /// <summary>Log shown by the dialog currently open on this thread (the callback reads it).</summary>
    [ThreadStatic]
    private static string? t_logPath;

    [StructLayout(LayoutKind.Sequential)]
    private struct OPENASINFO
    {
        public char* pcszFile;
        public char* pcszClass;
        public int oaifInFlags;
    }

    [LibraryImport("shell32.dll")]
    private static partial int SHOpenWithDialog(nint hwnd, OPENASINFO* info);

    [LibraryImport("shlwapi.dll", EntryPoint = "AssocQueryStringW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int AssocQueryString(uint flags, int str, string pszAssoc, string? pszExtra, char* pszOut, ref uint pcchOut);

    /// <summary>
    /// Opens a text file (the error log) in the user's text app, e.g. Notepad. If that app is Preview
    /// itself, or nothing is set, Windows' "open with" picker comes up instead.
    /// </summary>
    public static void OpenTextFile(string path, nint owner = 0)
    {
        if (!File.Exists(path)) return;
        try
        {
            string? exe = DefaultApp(Path.GetExtension(path));
            bool isPreview = exe is not null && (string.Equals(Path.GetFileName(exe), "Preview.exe", StringComparison.OrdinalIgnoreCase)
                || string.Equals(exe, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase));
            if (exe is not null && !isPreview)
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
                return;
            }

            fixed (char* file = path)
            {
                var info = new OPENASINFO { pcszFile = file, oaifInFlags = 0x1 | 0x4 }; // OAIF_ALLOW_REGISTRATION | OAIF_EXEC
                if (SHOpenWithDialog(owner, &info) >= 0) return;
            }
        }
        catch
        {
        }

        try
        {
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "notepad.exe"), $"\"{path}\"") { UseShellExecute = false })?.Dispose();
        }
        catch
        {
        }
    }

    private static string? DefaultApp(string extension)
    {
        char* buffer = stackalloc char[1024];
        uint length = 1024;
        // ASSOCF_NOTRUNCATE | ASSOCF_INIT_IGNOREUNKNOWN, ASSOCSTR_EXECUTABLE
        int hr = AssocQueryString(0x20 | 0x400, 2, extension, "open", buffer, ref length);
        if (hr < 0 || length == 0) return null;
        string exe = new(buffer);
        return exe.Length > 0 ? exe : null;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct TASKDIALOG_BUTTON
    {
        public int nButtonID;
        public char* pszButtonText;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct TASKDIALOGCONFIG
    {
        public uint cbSize;
        public nint hwndParent;
        public nint hInstance;
        public int dwFlags;
        public int dwCommonButtons;
        public char* pszWindowTitle;
        public nint pszMainIcon;
        public char* pszMainInstruction;
        public char* pszContent;
        public uint cButtons;
        public TASKDIALOG_BUTTON* pButtons;
        public int nDefaultButton;
        public uint cRadioButtons;
        public TASKDIALOG_BUTTON* pRadioButtons;
        public int nDefaultRadioButton;
        public char* pszVerificationText;
        public char* pszExpandedInformation;
        public char* pszExpandedControlText;
        public char* pszCollapsedControlText;
        public nint pszFooterIcon;
        public char* pszFooter;
        public delegate* unmanaged<nint, uint, nint, nint, nint, int> pfCallback;
        public nint lpCallbackData;
        public uint cxWidth;
    }

    [LibraryImport("comctl32.dll")]
    private static partial int TaskDialogIndirect(TASKDIALOGCONFIG* config, int* button, int* radio, int* verification);

    [LibraryImport("shell32.dll", EntryPoint = "ExtractIconExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint ExtractIconEx(string file, int index, nint* large, nint* small, uint count);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(nint icon);

    [LibraryImport("user32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBox(nint hWnd, string text, string caption, uint type);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(nint hWnd, nint after, int x, int y, int cx, int cy, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint hWnd);

    /// <summary>Shows the dialog and returns the id of the chosen button (or <paramref name="cancelId"/> on Esc/close).</summary>
    public static int Show(
        string title,
        string instruction,
        string content,
        IReadOnlyList<Choice> choices,
        int cancelId,
        Kind kind = Kind.Error,
        string? details = null,
        string? logPath = null,
        bool topmost = false,
        nint owner = 0)
    {
        try
        {
            return ShowTaskDialog(title, instruction, content, choices, cancelId, kind, details, logPath, topmost, owner);
        }
        catch (Exception)
        {
            // No Task Dialog (missing common controls 6): plain message box, first choice = Yes/OK.
            string text = $"{instruction}\n\n{content}" + (logPath is null ? string.Empty : $"\n\n기록: {logPath}");
            uint icon = kind switch { Kind.Error => 0x10u, Kind.Warning => 0x30u, _ => 0x40u };
            uint flags = icon | (topmost ? 0x40000u | 0x10000u : 0u) | (choices.Count > 1 ? 0x4u : 0x0u);
            int answer = MessageBox(owner, text, title, flags);
            return choices.Count > 1 ? (answer == 6 ? choices[0].Id : cancelId) : choices.Count == 1 ? choices[0].Id : cancelId;
        }
    }

    private static int ShowTaskDialog(string title, string instruction, string content, IReadOnlyList<Choice> choices, int cancelId,
        Kind kind, string? details, string? logPath, bool topmost, nint owner)
    {
        // Command links put an optional note on a second line.
        var labels = choices.Select(c => c.Note is null ? c.Text : $"{c.Text}\n{c.Note}").ToArray();
        bool hasLog = logPath is not null && File.Exists(logPath);

        // Like Windows' own "작동이 중지되었습니다" window: app icon, arrow buttons, and
        // "문제에 관한 정보 보기" at the bottom with the details and a link to the log.
        string? expanded = string.IsNullOrWhiteSpace(details) ? null : details.Trim();
        if (hasLog)
        {
            string link = $"<a href=\"{logPath}\">오류 기록 열기</a> (메모장 같은 텍스트 앱으로 열려요)";
            expanded = expanded is null ? link : $"{expanded}\n\n{link}";
        }

        nint appIcon = 0;
        if (Environment.ProcessPath is { } exe)
        {
            try { ExtractIconEx(exe, 0, &appIcon, null, 1); } catch { }
        }


        var handles = new List<GCHandle>();
        char* Pin(string? s)
        {
            if (s is null) return null;
            var h = GCHandle.Alloc(s, GCHandleType.Pinned);
            handles.Add(h);
            return (char*)h.AddrOfPinnedObject();
        }

        try
        {
            int count = choices.Count;
            var buttons = stackalloc TASKDIALOG_BUTTON[Math.Max(1, count)];
            for (int i = 0; i < choices.Count; i++)
            {
                buttons[i] = new TASKDIALOG_BUTTON { nButtonID = choices[i].Id, pszButtonText = Pin(labels[i]) };
            }

            t_logPath = hasLog ? logPath : null;

            var config = new TASKDIALOGCONFIG
            {
                cbSize = (uint)sizeof(TASKDIALOGCONFIG),
                hwndParent = owner,
                dwFlags = TDF_ALLOW_DIALOG_CANCELLATION | TDF_EXPAND_FOOTER_AREA | TDF_ENABLE_HYPERLINKS
                    | (count > 0 ? TDF_USE_COMMAND_LINKS : 0) | (appIcon != 0 ? TDF_USE_HICON_MAIN : 0)
                    | (owner != 0 ? TDF_POSITION_RELATIVE_TO_WINDOW : 0),
                pszWindowTitle = Pin(title),
                pszMainIcon = appIcon != 0 ? appIcon : kind switch { Kind.Error => 0xFFFE, Kind.Warning => 0xFFFF, _ => 0xFFFD },
                pszMainInstruction = Pin(instruction),
                pszContent = Pin(content),
                cButtons = (uint)count,
                pButtons = count > 0 ? buttons : null,
                nDefaultButton = choices.Count > 0 ? choices[0].Id : 0,
                pszExpandedInformation = Pin(expanded),
                pszExpandedControlText = Pin("문제에 관한 정보 숨기기"),
                pszCollapsedControlText = Pin("문제에 관한 정보 보기"),
                pfCallback = &Callback,
                lpCallbackData = topmost ? 1 : 0,
            };
            if (choices.Count == 0) config.dwCommonButtons = 0x20; // 닫기

            int pressed = 0;
            int hr = TaskDialogIndirect(&config, &pressed, null, null);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);
            // IDCANCEL (Esc, title bar X) and the common 닫기 button map to the cancel choice.
            return pressed is 2 or 8 ? cancelId : pressed;
        }
        finally
        {
            t_logPath = null;
            if (appIcon != 0) DestroyIcon(appIcon);
            foreach (var h in handles) h.Free();
        }
    }

    [UnmanagedCallersOnly]
    private static int Callback(nint hwnd, uint notification, nint wParam, nint lParam, nint refData)
    {
        try
        {
            switch (notification)
            {
                case TDN_CREATED when refData != 0:
                    // The crash watchdog has no window of its own: make sure the notice isn't hidden.
                    SetWindowPos(hwnd, -1, 0, 0, 0, 0, 0x0001 | 0x0002);
                    SetForegroundWindow(hwnd);
                    break;
                case TDN_BUTTON_CLICKED when wParam == OpenLogId:
                    if (t_logPath is { } log) OpenTextFile(log, hwnd);
                    return 1; // S_FALSE: keep the dialog open
                case TDN_HYPERLINK_CLICKED when lParam != 0:
                    OpenTextFile(new string((char*)lParam), hwnd);
                    break;
            }
        }
        catch
        {
        }

        return 0;
    }
}
