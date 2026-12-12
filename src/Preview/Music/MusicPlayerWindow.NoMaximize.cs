using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace Preview.Music;

/// <summary>
/// The player never maximizes: not by double-clicking the title, not by Win+Up, not by snapping.
/// The window procedure swallows the requests; if one gets through anyway it is undone at once.
/// </summary>
public sealed partial class MusicPlayerWindow
{
    private const uint WM_SYSCOMMAND = 0x0112;
    private const uint WM_NCLBUTTONDBLCLK = 0x00A3;
    private const int SC_MAXIMIZE = 0xF030;
    private const nuint SubclassId = 0x50524D50; // "PRMP"

    private static nint s_playerHwnd;

    private unsafe void BlockMaximize()
    {
        try
        {
            nint hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id);
            s_playerHwnd = hwnd;
            RegisterTaskbarMessage();
            SetWindowSubclass(hwnd, &NoMaximizeProc, SubclassId, 0);
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"block maximize: {ex.Message}");
        }

        AppWindow.Changed += (_, args) =>
        {
            if (!args.DidPresenterChange && !args.DidSizeChange) return;
            if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized } p)
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    try
                    {
                        p.Restore();
                        ApplyPlayerSize();
                    }
                    catch
                    {
                    }
                });
            }
        };
    }

    private static unsafe void RemoveMaximizeBlock()
    {
        try
        {
            if (s_playerHwnd != 0) RemoveWindowSubclass(s_playerHwnd, &NoMaximizeProc, SubclassId);
        }
        catch
        {
        }

        s_playerHwnd = 0;
    }

    /// <summary>The same for a side window (equalizer, play list, lyrics, info).</summary>
    private static unsafe void BlockMaximize(Window w)
    {
        try
        {
            nint hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(w.AppWindow.Id);
            SetWindowSubclass(hwnd, &NoMaximizeProc, SubclassId, 0);
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"block maximize (side): {ex.Message}");
        }

        w.AppWindow.Changed += (_, args) =>
        {
            if ((args.DidPresenterChange || args.DidSizeChange) && w.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized } p)
                w.DispatcherQueue.TryEnqueue(() => { try { p.Restore(); } catch { } });
        };
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe nint NoMaximizeProc(nint hwnd, uint msg, nint wParam, nint lParam, nuint id, nuint data)
    {
        // A .NET exception must never leave a window procedure: Windows ends the app (0xC000041D).
        try
        {
            if (msg == 0x0082 /* WM_NCDESTROY */) RemoveWindowSubclass(hwnd, &NoMaximizeProc, SubclassId);
            if (msg == WM_NCLBUTTONDBLCLK) return 0;
            if (hwnd == s_playerHwnd && HandleTaskbarMessage(msg, wParam)) return 0;
            if (msg == WM_SYSCOMMAND && ((int)wParam & 0xFFF0) == SC_MAXIMIZE) return 0;
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"window proc: {ex.Message}");
        }

        return DefSubclassProc(hwnd, msg, wParam, lParam);
    }

    [LibraryImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SetWindowSubclass(nint hwnd, delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nuint, nuint, nint> proc, nuint id, nuint data);

    [LibraryImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool RemoveWindowSubclass(nint hwnd, delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nuint, nuint, nint> proc, nuint id);

    [LibraryImport("comctl32.dll")]
    private static partial nint DefSubclassProc(nint hwnd, uint msg, nint wParam, nint lParam);
}
