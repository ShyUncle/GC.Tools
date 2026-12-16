using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using DynamicWallpaper.Logging;

namespace DynamicWallpaper;

/// <summary>
/// 桌面窗口控制器：通过 Win32 枚举并最小化「其它」应用窗口来露出桌面，
/// 替代 Shell.Application.MinimizeAll / UndoMinimizeAll。
///
/// 不用 Shell.Application 的原因：
/// - MinimizeAll 是全局 toggle，易与用户手动 Win+D 状态冲突；
/// - 它会把已挂载到桌面的壁纸窗口一起收起（视频壁纸因此不显示）；
/// - UndoMinimizeAll 配对状态不稳定，结束后窗口无法可靠恢复。
///
/// 本控制器只最小化「其它可见、有标题的普通应用窗口」，并精确记录句柄，
/// 结束时逐一恢复；壁纸窗口、预览浮窗、本程序窗口均被排除，绝不影响它们。
/// </summary>
public static class DesktopWindowController
{
    private const int SW_MINIMIZE = 6;
    private const int SW_RESTORE = 9;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    /// <summary>最小化除 exclude 之外的其它可见应用窗口，返回被最小化的窗口句柄。</summary>
    public static List<IntPtr> MinimizeOthers(IEnumerable<IntPtr> exclude)
    {
        var excluded = new HashSet<IntPtr>(exclude);
        var minimized = new List<IntPtr>();

        try
        {
            EnumWindows((hwnd, _) =>
            {
                if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return true; // 跳过不可见/已最小化
                if (excluded.Contains(hwnd)) return true;

                var cls = new StringBuilder(64);
                GetClassName(hwnd, cls, cls.Capacity);
                var className = cls.ToString();
                // 系统桌面 / 任务栏 / UWP 隐藏核心窗口：不处理
                if (className is "Progman" or "WorkerW" or "Shell_TrayWnd"
                    or "Shell_SecondaryTrayWnd" or "Windows.UI.Core.CoreWindow")
                    return true;

                var title = new StringBuilder(512);
                GetWindowText(hwnd, title, title.Capacity);
                if (title.Length == 0) return true; // 无标题的辅助窗口不动

                if (ShowWindow(hwnd, SW_MINIMIZE))
                    minimized.Add(hwnd);
                return true;
            }, IntPtr.Zero);
        }
        catch (Exception ex)
        {
            ErrorLogger.Log(ex, "预览-最小化其它窗口");
        }

        return minimized;
    }

    /// <summary>恢复此前被 MinimizeOthers 最小化的窗口。</summary>
    public static void Restore(IEnumerable<IntPtr> windows)
    {
        foreach (var h in windows)
        {
            try
            {
                if (IsWindow(h))
                    ShowWindow(h, SW_RESTORE);
            }
            catch
            {
                // 忽略已销毁的窗口
            }
        }
    }
}
