using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace YajarvisHub;

public sealed class GlobalHotkeys : NativeWindow, IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_WIN = 0x0008;
    private const uint MOD_NOREPEAT = 0x4000;

    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private readonly Dictionary<int, string> _actions = new();
    private readonly Action<string> _callback;

    public GlobalHotkeys(Action<string> callback)
    {
        _callback = callback;
        CreateHandle(new CreateParams());
    }

    public void Reload(JsonObject cfg)
    {
        foreach (var id in _actions.Keys) UnregisterHotKey(Handle, id);
        _actions.Clear();

        int nextId = 1;
        foreach (var key in new[] { "trigger", "toggle_wakeword", "play_pause", "next_track", "prev_track", "toggle_panel" })
        {
            var spec = cfg[key]?.ToString() ?? "";
            if (TryParse(spec, out uint mods, out uint vk))
            {
                if (RegisterHotKey(Handle, nextId, mods | MOD_NOREPEAT, vk))
                    _actions[nextId++] = key;
            }
        }
    }

    private static bool TryParse(string spec, out uint mods, out uint vk)
    {
        mods = 0; vk = 0;
        if (string.IsNullOrWhiteSpace(spec)) return false;
        string keyTok = "";
        foreach (var raw in spec.Split('+'))
        {
            var t = raw.Trim().ToUpperInvariant();
            if (t is "CTRL" or "CONTROL") mods |= MOD_CONTROL;
            else if (t == "ALT") mods |= MOD_ALT;
            else if (t == "SHIFT") mods |= MOD_SHIFT;
            else if (t is "WIN" or "SUPER") mods |= MOD_WIN;
            else keyTok = t;
        }
        vk = keyTok switch
        {
            "SPACE" => 0x20, "ENTER" or "RETURN" => 0x0D, "ESC" or "ESCAPE" => 0x1B, "TAB" => 0x09,
            "LEFT" => 0x25, "UP" => 0x26, "RIGHT" => 0x27, "DOWN" => 0x28,
            "INSERT" => 0x2D, "DELETE" => 0x2E, "HOME" => 0x24, "END" => 0x23,
            "PGUP" => 0x21, "PGDN" => 0x22,
            "F1" => 0x70, "F2" => 0x71, "F3" => 0x72, "F4" => 0x73, "F5" => 0x74, "F6" => 0x75,
            "F7" => 0x76, "F8" => 0x77, "F9" => 0x78, "F10" => 0x79, "F11" => 0x7A, "F12" => 0x7B,
            _ when keyTok.Length == 1 && char.IsLetterOrDigit(keyTok[0]) => keyTok[0],
            _ => 0
        };
        return vk != 0;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY && _actions.TryGetValue(m.WParam.ToInt32(), out var action))
        {
            _callback(action);
            return;
        }
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        foreach (var id in _actions.Keys) UnregisterHotKey(Handle, id);
        DestroyHandle();
    }
}
