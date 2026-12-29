using System;

namespace Athena.UI.Services.Platform;

/// <summary>纯解析器：将配置中的快捷键字符串（如 "Primary+Shift+G"）拆分为修饰键与字母/功能键。</summary>
public readonly record struct GlauxShortcutSpec(
    bool Primary,
    bool Control,
    bool Alt,
    bool Shift,
    bool Meta,
    string KeyName)
{
    public static bool TryParse(string? gesture, out GlauxShortcutSpec spec)
    {
        spec = default;
        if (string.IsNullOrWhiteSpace(gesture)) return false;

        bool primary = false, ctrl = false, alt = false, shift = false, meta = false;
        string? key = null;
        var parts = gesture.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var raw in parts)
        {
            if (raw.Equals("Primary", StringComparison.OrdinalIgnoreCase)
                || raw.Equals("CmdOrCtrl", StringComparison.OrdinalIgnoreCase))
                primary = true;
            else if (raw.Equals("Ctrl", StringComparison.OrdinalIgnoreCase)
                     || raw.Equals("Control", StringComparison.OrdinalIgnoreCase))
                ctrl = true;
            else if (raw.Equals("Alt", StringComparison.OrdinalIgnoreCase)
                     || raw.Equals("Option", StringComparison.OrdinalIgnoreCase))
                alt = true;
            else if (raw.Equals("Shift", StringComparison.OrdinalIgnoreCase))
                shift = true;
            else if (raw.Equals("Meta", StringComparison.OrdinalIgnoreCase)
                     || raw.Equals("Cmd", StringComparison.OrdinalIgnoreCase)
                     || raw.Equals("Command", StringComparison.OrdinalIgnoreCase)
                     || raw.Equals("Win", StringComparison.OrdinalIgnoreCase))
                meta = true;
            else
                key = raw.ToUpperInvariant();
        }

        if (string.IsNullOrWhiteSpace(key)) return false;
        spec = new GlauxShortcutSpec(primary, ctrl, alt, shift, meta, key);
        return true;
    }

    public bool MatchesAvalonia(Avalonia.Input.Key key, Avalonia.Input.KeyModifiers modifiers, bool isMacOs)
    {
        var expected = Avalonia.Input.KeyModifiers.None;
        if (Primary) expected |= isMacOs ? Avalonia.Input.KeyModifiers.Meta : Avalonia.Input.KeyModifiers.Control;
        if (Control) expected |= Avalonia.Input.KeyModifiers.Control;
        if (Alt) expected |= Avalonia.Input.KeyModifiers.Alt;
        if (Shift) expected |= Avalonia.Input.KeyModifiers.Shift;
        if (Meta) expected |= Avalonia.Input.KeyModifiers.Meta;

        if (modifiers != expected) return false;
        return Enum.TryParse<Avalonia.Input.Key>(KeyName, ignoreCase: true, out var parsedKey)
               && key == parsedKey;
    }
}
