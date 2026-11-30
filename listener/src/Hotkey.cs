using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Listener;

/// <summary>
/// A system-wide key combination ("Ctrl+Alt+Shift+D"): Windows sends it to this thread whichever window has the keyboard,
/// and onPress runs on that thread. The listener has no window, so the thread keeps a message loop of its own. Any key
/// name from System.Windows.Forms.Keys works (D, F9, Pause, Scroll, D5 for the 5 key), with Ctrl, Alt, Shift and Win.
/// Registering fails, logged, when another program already holds the combination; the listener runs on without it.
/// </summary>
public static class Hotkey
{
    const uint ModAlt = 0x1, ModControl = 0x2, ModShift = 0x4, ModWin = 0x8, ModNoRepeat = 0x4000;
    const uint WmHotkey = 0x0312;

    [StructLayout(LayoutKind.Sequential)]
    struct Msg { public IntPtr Hwnd; public uint Message; public IntPtr WParam; public IntPtr LParam; public uint Time; public int X, Y; }

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    static extern int GetMessage(out Msg msg, IntPtr hWnd, uint min, uint max);

    /// <summary>Starts listening for the combination on a background thread; false (logged) when it can't be used.</summary>
    public static bool Register(string combo, Action onPress, Action<string> log)
    {
        uint modifiers = 0;
        Keys? key = null;
        foreach (var part in combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            switch (part.ToLowerInvariant())
            {
                case "ctrl" or "control": modifiers |= ModControl; break;
                case "alt": modifiers |= ModAlt; break;
                case "shift": modifiers |= ModShift; break;
                case "win" or "windows": modifiers |= ModWin; break;
                default:
                    if (Enum.TryParse<Keys>(part, true, out var k)) key = k;
                    else { log($"Hotkey {combo}: no key named {part}"); return false; }
                    break;
            }
        if (key == null) { log($"Hotkey {combo}: no key, only modifiers"); return false; }

        var registered = new TaskCompletionSource<bool>();
        new Thread(() =>
        {
            // The hotkey belongs to the thread that registers it: its WM_HOTKEY arrives in this thread's queue.
            if (!RegisterHotKey(IntPtr.Zero, 1, modifiers | ModNoRepeat, (uint)key))
            {
                log($"Hotkey {combo} could not be registered (error {Marshal.GetLastWin32Error()}: another program may hold it)");
                registered.SetResult(false);
                return;
            }
            registered.SetResult(true);
            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
                if (msg.Message == WmHotkey)
                    try { onPress(); }
                    catch (Exception ex) { log($"Hotkey {combo} failed: {ex.Message}"); }
        }) { IsBackground = true, Name = "Hotkey " + combo }.Start();
        return registered.Task.GetAwaiter().GetResult();
    }
}
