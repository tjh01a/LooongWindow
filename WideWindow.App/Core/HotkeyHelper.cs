using WideWindow.Interop;

namespace WideWindow.Core;

public static class HotkeyHelper
{
    public static bool TryParse(string? spec, out uint modifiers, out uint vk)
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
                    if (Enum.TryParse<Keys>(raw, ignoreCase: true, out var key) && key != Keys.None)
                    {
                        vk = (uint)key;
                    }
                    else if (p.Length == 1 && char.IsLetterOrDigit(p[0]))
                    {
                        vk = p[0];
                    }
                    else
                    {
                        return false;
                    }
                    break;
            }
        }

        // Require at least one modifier key so normal typing is never hijacked
        return vk != 0 && modifiers != 0;
    }

    public static string Format(bool ctrl, bool alt, bool shift, Keys key)
    {
        if (key is Keys.None or Keys.ControlKey or Keys.LControlKey or Keys.RControlKey
            or Keys.Menu or Keys.LMenu or Keys.RMenu
            or Keys.ShiftKey or Keys.LShiftKey or Keys.RShiftKey
            or Keys.LWin or Keys.RWin)
        {
            return string.Empty;
        }

        if (!ctrl && !alt && !shift) return string.Empty;

        var parts = new List<string>(4);
        if (ctrl) parts.Add("Ctrl");
        if (alt) parts.Add("Alt");
        if (shift) parts.Add("Shift");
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
