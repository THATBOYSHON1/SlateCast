using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using SlateCast.Shared.Models;
using Clipboard = System.Windows.Clipboard;

namespace SlateCast.Host.Wpf.Services;

/// <summary>
/// Win32 SendInput + media/hotkey/URL/clipboard executor for Couch Remote.
/// Security: callers MUST verify per-viewer AllowRemote == true before invoking Execute().
/// </summary>
public sealed class CouchRemoteService
{
    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;

    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;

    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;

    private const ushort VK_BACK = 0x08;
    private const ushort VK_TAB = 0x09;
    private const ushort VK_RETURN = 0x0D;
    private const ushort VK_SHIFT = 0x10;
    private const ushort VK_CONTROL = 0x11;
    private const ushort VK_MENU = 0x12; // Alt
    private const ushort VK_ESCAPE = 0x1B;
    private const ushort VK_SPACE = 0x20;
    private const ushort VK_LEFT = 0x25;
    private const ushort VK_RIGHT = 0x27;
    private const ushort VK_LWIN = 0x5B;
    private const ushort VK_F11 = 0x7A;
    private const ushort VK_VOLUME_MUTE = 0xAD;
    private const ushort VK_VOLUME_DOWN = 0xAE;
    private const ushort VK_VOLUME_UP = 0xAF;
    private const ushort VK_MEDIA_NEXT_TRACK = 0xB0;
    private const ushort VK_MEDIA_PREV_TRACK = 0xB1;
    private const ushort VK_MEDIA_PLAY_PAUSE = 0xB3;

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public nint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public nint dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);

    public bool GlobalKillActive { get; set; }

    public bool Execute(RemoteCommandDto cmd, Action<string>? onHostAction = null, nint targetWindowHwnd = 0)
    {
        if (GlobalKillActive) return false;

        switch (cmd.Kind)
        {
            case "mouse_move":
                SendMouse(MOUSEEVENTF_MOVE, (int)Math.Round(cmd.Dx), (int)Math.Round(cmd.Dy), 0);
                return true;

            case "mouse_click":
                if (cmd.Action == "right")
                {
                    SendMouse(MOUSEEVENTF_RIGHTDOWN, 0, 0, 0);
                    SendMouse(MOUSEEVENTF_RIGHTUP, 0, 0, 0);
                }
                else
                {
                    SendMouse(MOUSEEVENTF_LEFTDOWN, 0, 0, 0);
                    SendMouse(MOUSEEVENTF_LEFTUP, 0, 0, 0);
                }
                return true;

            case "mouse_down":
                SendMouse(MOUSEEVENTF_LEFTDOWN, 0, 0, 0);
                return true;

            case "mouse_up":
                SendMouse(MOUSEEVENTF_LEFTUP, 0, 0, 0);
                return true;

            case "scroll":
                SendMouse(MOUSEEVENTF_WHEEL, 0, 0, (uint)(int)Math.Round(cmd.Dy * 120.0));
                return true;

            case "media":
                return HandleMedia(cmd.Action);

            case "hotkey":
                return HandleHotkey(cmd.Action);

            case "key":
                return HandleSingleKey(cmd.Action);

            case "text":
                if (!string.IsNullOrEmpty(cmd.Text))
                {
                    SendUnicodeText(cmd.Text);
                    return true;
                }
                return false;

            case "open_url":
                if (!string.IsNullOrWhiteSpace(cmd.Text) &&
                    Uri.TryCreate(cmd.Text.Trim(), UriKind.Absolute, out var uri) &&
                    (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                {
                    Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
                    return true;
                }
                return false;

            case "clipboard":
                if (!string.IsNullOrEmpty(cmd.Text))
                {
                    System.Windows.Application.Current?.Dispatcher.Invoke(() => Clipboard.SetText(cmd.Text));
                    return true;
                }
                return false;

            case "host_action":
                if (cmd.Action == "focus_window" && targetWindowHwnd != 0)
                {
                    SetForegroundWindow(targetWindowHwnd);
                    return true;
                }
                if (!string.IsNullOrWhiteSpace(cmd.Action))
                {
                    onHostAction?.Invoke(cmd.Action);
                    return true;
                }
                return false;

            default:
                return false;
        }
    }

    private static bool HandleMedia(string? action)
    {
        switch (action)
        {
            case "play_pause": TapKey(VK_MEDIA_PLAY_PAUSE); return true;
            case "mute": TapKey(VK_VOLUME_MUTE); return true;
            case "vol_down": TapKey(VK_VOLUME_DOWN); return true;
            case "vol_up": TapKey(VK_VOLUME_UP); return true;
            case "prev": TapKey(VK_MEDIA_PREV_TRACK); return true;
            case "next": TapKey(VK_MEDIA_NEXT_TRACK); return true;
            case "seek_back": TapKey(VK_LEFT); return true;
            case "seek_fwd": TapKey(VK_RIGHT); return true;
            case "seek_j": TapKey(0x4A); return true; // J
            case "seek_l": TapKey(0x4C); return true; // L
            case "fullscreen": TapKey(0x46); return true; // F
            case "escape": TapKey(VK_ESCAPE); return true;
            default: return false;
        }
    }

    private static bool HandleSingleKey(string? key)
    {
        switch (key)
        {
            case "Enter": TapKey(VK_RETURN); return true;
            case "Backspace": TapKey(VK_BACK); return true;
            case "Space": TapKey(VK_SPACE); return true;
            case "Escape": TapKey(VK_ESCAPE); return true;
            case "Tab": TapKey(VK_TAB); return true;
            case "F11": TapKey(VK_F11); return true;
            case "Ctrl": TapKey(VK_CONTROL); return true;
            case "Shift": TapKey(VK_SHIFT); return true;
            case "Alt": TapKey(VK_MENU); return true;
            case "Win": TapKey(VK_LWIN); return true;
            default: return false;
        }
    }

    private static bool HandleHotkey(string? combo)
    {
        switch (combo)
        {
            case "Ctrl+C": SendCombo(VK_CONTROL, 0x43); return true;
            case "Ctrl+V": SendCombo(VK_CONTROL, 0x56); return true;
            case "Alt+Tab": SendCombo(VK_MENU, VK_TAB); return true;
            default: return false;
        }
    }

    private static void SendMouse(uint flags, int dx, int dy, uint mouseData)
    {
        var input = new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion { mi = new MOUSEINPUT { dx = dx, dy = dy, dwFlags = flags, mouseData = mouseData } }
        };
        _ = SendInput(1, [input], Marshal.SizeOf<INPUT>());
    }

    private static void TapKey(ushort vk)
    {
        var inputs = new[]
        {
            new INPUT { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wVk = vk } } },
            new INPUT { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wVk = vk, dwFlags = KEYEVENTF_KEYUP } } }
        };
        _ = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    private static void SendCombo(ushort modifier, ushort key)
    {
        var inputs = new[]
        {
            new INPUT { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wVk = modifier } } },
            new INPUT { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wVk = key } } },
            new INPUT { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wVk = key, dwFlags = KEYEVENTF_KEYUP } } },
            new INPUT { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wVk = modifier, dwFlags = KEYEVENTF_KEYUP } } }
        };
        _ = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    private static void SendUnicodeText(string text)
    {
        var list = new List<INPUT>(text.Length * 2);
        foreach (var ch in text)
        {
            list.Add(new INPUT { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wScan = ch, dwFlags = KEYEVENTF_UNICODE } } });
            list.Add(new INPUT { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wScan = ch, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP } } });
        }
        _ = SendInput((uint)list.Count, [.. list], Marshal.SizeOf<INPUT>());
    }
}
