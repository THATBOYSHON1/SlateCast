using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace SlateCast.Host.Wpf.Services;

/// <summary>
/// Privacy & exclusion engine:
/// - Self-exclusion via SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE)
/// - Process/window blackout rectangles painted onto captured BGRA frames before encoding
/// - Optional taskbar/notification mask in monitor mode
/// - Auto-curtain keyword guard on the active foreground window title
/// - Clean matte #10151C Privacy Curtain slate generator
/// </summary>
public sealed class PrivacyEngineService
{
    private const uint WDA_NONE = 0x00000000;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

    private delegate bool EnumWindowsProc(nint hWnd, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(nint hWnd, uint dwAffinity);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint hWnd, StringBuilder lpString, int nMaxCount);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    // Matte #10151C in BGRA order: B=0x1C, G=0x15, R=0x10, A=0xFF
    private const byte CurtainB = 0x1C;
    private const byte CurtainG = 0x15;
    private const byte CurtainR = 0x10;
    private const byte CurtainA = 0xFF;

    // Border #2C3E56 in BGRA order
    private const byte BorderB = 0x56;
    private const byte BorderG = 0x3E;
    private const byte BorderR = 0x2C;

    private byte[]? _cachedCurtain;
    private int _curtainW;
    private int _curtainH;

    public bool HideSelfFromCapture(nint hwnd, bool exclude)
    {
        if (hwnd == 0) return false;
        try
        {
            return SetWindowDisplayAffinity(hwnd, exclude ? WDA_EXCLUDEFROMCAPTURE : WDA_NONE);
        }
        catch
        {
            return false;
        }
    }

    public bool ShouldTriggerAutoCurtain(IReadOnlyCollection<string> excludedProcesses, IReadOnlyCollection<string> keywords)
    {
        var fg = GetForegroundWindow();
        if (fg == 0) return false;

        if (keywords.Count > 0)
        {
            var sb = new StringBuilder(256);
            _ = GetWindowText(fg, sb, sb.Capacity);
            var title = sb.ToString();
            if (!string.IsNullOrWhiteSpace(title) &&
                keywords.Any(k => !string.IsNullOrWhiteSpace(k) && title.Contains(k, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        if (excludedProcesses.Count > 0)
        {
            _ = GetWindowThreadProcessId(fg, out var pid);
            if (pid != 0 && pid != (uint)Environment.ProcessId)
            {
                try
                {
                    using var p = Process.GetProcessById((int)pid);
                    var name = p.ProcessName;
                    if (excludedProcesses.Any(ex => !string.IsNullOrWhiteSpace(ex) && name.Contains(ex, StringComparison.OrdinalIgnoreCase)))
                    {
                        return true;
                    }
                }
                catch
                {
                    // process exited
                }
            }
        }

        return false;
    }

    public byte[] GetCurtainFrame(int width, int height)
    {
        if (_cachedCurtain is not null && _curtainW == width && _curtainH == height)
            return _cachedCurtain;

        var buf = new byte[width * height * 4];
        for (var i = 0; i < buf.Length; i += 4)
        {
            buf[i] = CurtainB;
            buf[i + 1] = CurtainG;
            buf[i + 2] = CurtainR;
            buf[i + 3] = CurtainA;
        }

        // Draw subtle matte center accent frame (no clutter)
        var boxW = Math.Min(width / 2, 360);
        var boxH = Math.Min(height / 4, 88);
        var x0 = (width - boxW) / 2;
        var y0 = (height - boxH) / 2;
        DrawRectBorder(buf, width, height, x0, y0, boxW, boxH, 2);

        _cachedCurtain = buf;
        _curtainW = width;
        _curtainH = height;
        return buf;
    }

    public void ApplyMonitorRedactions(
        byte[] bgraFrame,
        int frameWidth,
        int frameHeight,
        int monitorLeft,
        int monitorTop,
        bool maskTaskbar,
        IReadOnlyCollection<string> excludedProcesses)
    {
        if (bgraFrame.Length < frameWidth * frameHeight * 4) return;

        // 1. Optional taskbar & toast notification corner mask (bottom 48px)
        if (maskTaskbar && frameHeight > 60)
        {
            FillRect(bgraFrame, frameWidth, frameHeight, 0, frameHeight - 48, frameWidth, 48);
        }

        // 2. Excluded app windows painted in Z-order
        if (excludedProcesses.Count == 0) return;

        var normalized = excludedProcesses
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .ToArray();
        if (normalized.Length == 0) return;

        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd) || IsIconic(hWnd)) return true;

            GetWindowThreadProcessId(hWnd, out uint pid);
            if (pid == 0 || pid == (uint)Environment.ProcessId) return true;

            string procName;
            try
            {
                using var proc = Process.GetProcessById((int)pid);
                procName = proc.ProcessName;
            }
            catch
            {
                return true;
            }

            if (!normalized.Any(ex => procName.Contains(ex, StringComparison.OrdinalIgnoreCase)))
                return true;

            if (!GetWindowRect(hWnd, out var rect)) return true;

            var x = rect.Left - monitorLeft;
            var y = rect.Top - monitorTop;
            var w = rect.Right - rect.Left;
            var h = rect.Bottom - rect.Top;

            FillRect(bgraFrame, frameWidth, frameHeight, x, y, w, h);
            DrawRectBorder(bgraFrame, frameWidth, frameHeight, x, y, w, h, 2);
            return true;
        }, 0);
    }

    private static void FillRect(byte[] buf, int imgW, int imgH, int x, int y, int w, int h)
    {
        var x0 = Math.Clamp(x, 0, imgW);
        var y0 = Math.Clamp(y, 0, imgH);
        var x1 = Math.Clamp(x + w, 0, imgW);
        var y1 = Math.Clamp(y + h, 0, imgH);
        if (x1 <= x0 || y1 <= y0) return;

        for (var row = y0; row < y1; row++)
        {
            var rowOffset = row * imgW * 4;
            for (var col = x0; col < x1; col++)
            {
                var idx = rowOffset + col * 4;
                buf[idx] = CurtainB;
                buf[idx + 1] = CurtainG;
                buf[idx + 2] = CurtainR;
                buf[idx + 3] = CurtainA;
            }
        }
    }

    private static void DrawRectBorder(byte[] buf, int imgW, int imgH, int x, int y, int w, int h, int thickness)
    {
        var x0 = Math.Clamp(x, 0, imgW - 1);
        var y0 = Math.Clamp(y, 0, imgH - 1);
        var x1 = Math.Clamp(x + w - 1, 0, imgW - 1);
        var y1 = Math.Clamp(y + h - 1, 0, imgH - 1);
        if (x1 <= x0 || y1 <= y0) return;

        for (var t = 0; t < thickness; t++)
        {
            var top = Math.Min(y0 + t, imgH - 1);
            var bot = Math.Max(y1 - t, 0);
            for (var col = x0; col <= x1; col++)
            {
                SetPixel(buf, imgW, col, top, BorderB, BorderG, BorderR);
                SetPixel(buf, imgW, col, bot, BorderB, BorderG, BorderR);
            }
            var left = Math.Min(x0 + t, imgW - 1);
            var right = Math.Max(x1 - t, 0);
            for (var row = y0; row <= y1; row++)
            {
                SetPixel(buf, imgW, left, row, BorderB, BorderG, BorderR);
                SetPixel(buf, imgW, right, row, BorderB, BorderG, BorderR);
            }
        }
    }

    private static void SetPixel(byte[] buf, int imgW, int x, int y, byte b, byte g, byte r)
    {
        var idx = (y * imgW + x) * 4;
        buf[idx] = b;
        buf[idx + 1] = g;
        buf[idx + 2] = r;
        buf[idx + 3] = 0xFF;
    }
}
