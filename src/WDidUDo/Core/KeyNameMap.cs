namespace WDidUDo.Core;

/// <summary>
/// Converts Win32 Virtual-Key codes (VK_*) into concise human-readable key labels.
/// </summary>
public static class KeyNameMap
{
    public static string GetDisplayName(int vk)
    {
        if (vk is >= 0x41 and <= 0x5A) // A-Z
            return ((char)vk).ToString();

        if (vk is >= 0x30 and <= 0x39) // 0-9
            return ((char)vk).ToString();

        if (vk is >= 0x70 and <= 0x87) // F1-F24
            return $"F{vk - 0x6F}";

        if (vk is >= 0x60 and <= 0x69) // Numpad 0-9
            return $"Num {vk - 0x60}";

        return vk switch
        {
            0x08 => "Backspace",
            0x09 => "Tab",
            0x0D => "Enter",
            0x10 => "Shift",
            0xA0 => "LShift",
            0xA1 => "RShift",
            0x11 => "Ctrl",
            0xA2 => "LCtrl",
            0xA3 => "RCtrl",
            0x12 => "Alt",
            0xA4 => "LAlt",
            0xA5 => "RAlt",
            0x14 => "CapsLock",
            0x1B => "Esc",
            0x20 => "Space",
            0x21 => "PageUp",
            0x22 => "PageDown",
            0x23 => "End",
            0x24 => "Home",
            0x25 => "Left",
            0x26 => "Up",
            0x27 => "Right",
            0x28 => "Down",
            0x2D => "Insert",
            0x2E => "Delete",
            0x5B => "LWin",
            0x5C => "RWin",
            0x6A => "Num *",
            0x6B => "Num +",
            0x6D => "Num -",
            0x6E => "Num .",
            0x6F => "Num /",
            0xBA => ";",
            0xBB => "=",
            0xBC => ",",
            0xBD => "-",
            0xBE => ".",
            0xBF => "/",
            0xC0 => "`",
            0xDB => "[",
            0xDC => "\\",
            0xDD => "]",
            0xDE => "'",
            _ => $"VK_0x{vk:X2}"
        };
    }

    public static Dictionary<string, string> BuildLabelMap(IReadOnlyDictionary<string, int> bindings)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in bindings)
        {
            result[kv.Key] = GetDisplayName(kv.Value);
        }
        return result;
    }
}
