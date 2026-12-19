using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using SharpDX.DXGI;

namespace SlateCast.Host.Wpf.Capture;

/// <summary>
/// Enumerates connected DXGI displays and visible top-level application windows.
/// Filters out cloaked UWP helpers (DWMWA_CLOAKED), tool windows, zero-size windows, and SlateCast itself.
/// </summary>
public static class CaptureEnumerator
{
    private const int DWMWA_CLOAKED = 14;
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    private delegate bool EnumWindowsProc(nint hWnd, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLength(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(nint hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    public static IReadOnlyList<CaptureSourceItem> EnumerateSources()
    {
        var items = new List<CaptureSourceItem>();
        var selfPid = (uint)Environment.ProcessId;

        try
        {
            using var factory = new Factory1();
            for (var adapterIndex = 0; adapterIndex < factory.Adapters1.Length; adapterIndex++)
            {
                using var adapter = factory.Adapters1[adapterIndex];
                for (var outputIndex = 0; outputIndex < adapter.Outputs.Length; outputIndex++)
                {
                    using var output = adapter.Outputs[outputIndex];
                    var desc = output.Description;
                    var width = desc.DesktopBounds.Right - desc.DesktopBounds.Left;
                    var height = desc.DesktopBounds.Bottom - desc.DesktopBounds.Top;
                    var name = $"Display {items.Count + 1}: {desc.DeviceName.Replace("\\\\.\\", "")} ({width}x{height})";

                    items.Add(new CaptureSourceItem(
                        Id: $"display:{adapterIndex}:{outputIndex}",
                        DisplayName: name,
                        Kind: CaptureSourceKind.Display,
                        AdapterIndex: adapterIndex,
                        OutputIndex: outputIndex,
                        WindowHandle: 0,
                        Width: width,
                        Height: height));
                }
            }
        }
        catch
        {
            // ignore DXGI enumeration error
        }

        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd)) return true;

            var exStyle = GetWindowLong(hWnd, GWL_EXSTYLE);
            if ((exStyle & WS_EX_TOOLWINDOW) != 0) return true;

            if (DwmGetWindowAttribute(hWnd, DWMWA_CLOAKED, out var cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            GetWindowThreadProcessId(hWnd, out uint pid);
            if (pid == (uint)selfPid) return true;

            var len = GetWindowTextLength(hWnd);
            if (len <= 0) return true;

            if (!GetWindowRect(hWnd, out var rect)) return true;
            var w = rect.Right - rect.Left;
            var h = rect.Bottom - rect.Top;
            if (w < 160 || h < 120) return true;

            var sb = new StringBuilder(len + 1);
            _ = GetWindowText(hWnd, sb, sb.Capacity);
            var title = sb.ToString().Trim();
            if (string.IsNullOrWhiteSpace(title) || title == "Program Manager") return true;

            var procName = "App";
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                if (!string.IsNullOrWhiteSpace(proc.ProcessName)) procName = proc.ProcessName;
            }
            catch
            {
                // process may have exited
            }

            var shortTitle = title.Length > 38 ? title[..38] + "..." : title;
            items.Add(new CaptureSourceItem(
                Id: $"window:{hWnd}",
                DisplayName: $"[{procName}] {shortTitle}",
                Kind: CaptureSourceKind.Window,
                AdapterIndex: 0,
                OutputIndex: 0,
                WindowHandle: hWnd,
                Width: w,
                Height: h));

            return true;
        }, 0);

        return items;
    }
}
