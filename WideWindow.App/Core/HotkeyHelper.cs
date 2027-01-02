using WideWindow.Interop;

namespace WideWindow.Core;

public static class HotkeyHelper
{
    public static bool TryParse(string? spec, out uint modifiers, out uint vk, bool allowSingleKey = false)
    {
        modifiers = 0;
        vk = 0;
        if (string.IsNullOrWhiteSpace(spec)) return false;

        var parts = spec.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return false;

        foreach (var raw in parts)
        {
            string p = raw.ToUpperInvariant();
            switch (p)
            {
                case "CTRL":
                case "CONTROL":
                    modifiers |= Win32.MOD_CONTROL;
                    break;
                case "ALT":
                case "MENU":
                    modifiers |= Win32.MOD_ALT;
                    break;
                case "SHIFT":
                    modifiers |= Win32.MOD_SHIFT;
                    break;
                case "WIN":
                case "WINDOWS":
                    modifiers |= Win32.MOD_WIN;
                    break;
                default:
                    if (vk != 0) return false; // Reject multiple primary keys (e.g. "Ctrl+A+B")
                    if (p.Length == 1)
                    {
                        char ch = p[0];
                        if (ch >= '0' && ch <= '9')
                        {
                            vk = (uint)(Keys.D0 + (ch - '0'));
                            break;
                        }
                        if (ch >= 'A' && ch <= 'Z')
                        {
                            vk = ch;
                            break;
                        }
                        vk = ch switch
                        {
                            '`' => (uint)Keys.Oemtilde,
                            '-' => (uint)Keys.OemMinus,
                            '=' => (uint)Keys.Oemplus,
                            '[' => (uint)Keys.OemOpenBrackets,
                            ']' => (uint)Keys.OemCloseBrackets,
                            _ => 0
                        };
                        if (vk != 0) break;
                        return false;
                    }
                    if (!raw.Contains(',') && !int.TryParse(raw, out _) &&
                        Enum.TryParse<Keys>(raw, ignoreCase: true, out var key) &&
                        key != Keys.None && (uint)key <= 0xFF)
                    {
                        vk = (uint)key;
                    }
                    else
                    {
                        return false;
                    }
                    break;
            }
        }

        // Require at least one modifier key by default so normal typing is never hijacked
        return vk != 0 && (allowSingleKey || modifiers != 0);
    }

    public static string Format(bool ctrl, bool alt, bool shift, bool win, Keys key, bool allowSingleKey = false)
    {
        if (key is Keys.None or Keys.ControlKey or Keys.LControlKey or Keys.RControlKey
            or Keys.Menu or Keys.LMenu or Keys.RMenu
            or Keys.ShiftKey or Keys.RShiftKey or Keys.LShiftKey
            or Keys.LWin or Keys.RWin)
        {
            return string.Empty;
        }

        if (!allowSingleKey && !ctrl && !alt && !shift && !win) return string.Empty;

        var parts = new List<string>(5);
        if (ctrl) parts.Add("Ctrl");
        if (alt) parts.Add("Alt");
        if (shift) parts.Add("Shift");
        if (win) parts.Add("Win");
        parts.Add(FormatKeyName(key));
        return string.Join("+", parts);
    }

    private static string FormatKeyName(Keys key) => key switch
    {
        >= Keys.D0 and <= Keys.D9 => ((char)('0' + (key - Keys.D0))).ToString(),
        Keys.Oemtilde => "`",
        Keys.OemMinus => "-",
        Keys.Oemplus => "=",
        Keys.OemOpenBrackets => "[",
        Keys.OemCloseBrackets => "]",
        _ => key.ToString()
    };
}
