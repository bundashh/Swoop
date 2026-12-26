using System.Runtime.InteropServices;

namespace Swoop.Ui;

/// <summary>What to do with a mouse event while the pill is on screen.</summary>
public enum MouseVerdict
{
    /// <summary>The pill must receive clicks.</summary>
    Solid,
    /// <summary>Clicks must fall through the pill to the app underneath.</summary>
    ClickThrough,
    /// <summary>Drop the event: synthetic input aimed at a dialog or menu.</summary>
    Swallow,
    /// <summary>Not our business.</summary>
    Ignore,
}

/// <summary>Tells the owner's hardware input apart from the agent's synthetic input.</summary>
public static class InputOrigin
{
    const uint MouseInjected = 0x1 | 0x2;   // LLMHF_INJECTED | LLMHF_LOWER_IL_INJECTED
    const uint KeyInjected = 0x10 | 0x02;   // LLKHF_INJECTED | LLKHF_LOWER_IL_INJECTED
    const int OriginHardware = 1;

    public static bool IsInjectedMouse(uint flags) => (flags & MouseInjected) != 0;
    public static bool IsInjectedKey(uint flags) => (flags & KeyInjected) != 0;

    /// <summary>True only while handling a message that came from a real device. Posted, sent and injected input are all false.</summary>
    public static bool CurrentMessageIsHardware() =>
        UiNative.GetCurrentInputMessageSource(out var source) && source.OriginId == OriginHardware;

    public static MouseVerdict Judge(bool injected, bool overPill, bool overMenu, bool dialogOpen, bool busy)
    {
        if (injected)
        {
            if (overMenu || (overPill && dialogOpen)) return MouseVerdict.Swallow;
            return overPill ? MouseVerdict.ClickThrough : MouseVerdict.Ignore;
        }
        if (dialogOpen || overPill || overMenu || !busy) return MouseVerdict.Solid;
        return MouseVerdict.ClickThrough;
    }
}

/// <summary>
/// Low-level hooks, installed only while a task runs or a dialog is open. Windows calls them before it
/// hit-tests the event, so the pill can turn click-through in time for the agent's clicks.
/// </summary>
internal sealed class InputHooks : IDisposable
{
    readonly Func<Point, bool, bool> _mouse;   // (point, injected) -> swallow
    readonly Func<bool> _swallowInjectedKey;
    readonly UiNative.HookProc _mouseProc, _keyProc;
    nint _mouseHook, _keyHook;

    public InputHooks(Func<Point, bool, bool> mouse, Func<bool> swallowInjectedKey)
    {
        _mouse = mouse;
        _swallowInjectedKey = swallowInjectedKey;
        _mouseProc = OnMouse;
        _keyProc = OnKey;
    }

    public void Set(bool on)
    {
        if (on == (_mouseHook != 0)) return;
        if (on)
        {
            var module = UiNative.GetModuleHandleW(null);
            _mouseHook = UiNative.SetWindowsHookExW(UiNative.WH_MOUSE_LL, _mouseProc, module, 0);
            _keyHook = UiNative.SetWindowsHookExW(UiNative.WH_KEYBOARD_LL, _keyProc, module, 0);
        }
        else
        {
            UiNative.UnhookWindowsHookEx(_mouseHook);
            UiNative.UnhookWindowsHookEx(_keyHook);
            _mouseHook = _keyHook = 0;
        }
    }

    nint OnMouse(int code, nint wParam, nint lParam)
    {
        // MSLLHOOKSTRUCT: POINT pt; DWORD mouseData; DWORD flags
        if (code >= 0 && _mouse(new Point(Marshal.ReadInt32(lParam, 0), Marshal.ReadInt32(lParam, 4)),
                InputOrigin.IsInjectedMouse((uint)Marshal.ReadInt32(lParam, 12))))
            return 1;
        return UiNative.CallNextHookEx(0, code, wParam, lParam);
    }

    nint OnKey(int code, nint wParam, nint lParam)
    {
        // KBDLLHOOKSTRUCT: DWORD vkCode; DWORD scanCode; DWORD flags
        if (code >= 0 && InputOrigin.IsInjectedKey((uint)Marshal.ReadInt32(lParam, 8)) && _swallowInjectedKey())
            return 1;
        return UiNative.CallNextHookEx(0, code, wParam, lParam);
    }

    public void Dispose() => Set(false);
}

/// <summary>A text box that can refuse keystrokes that did not come from a real keyboard.</summary>
internal sealed class GuardedTextBox : TextBox
{
    public bool HardwareOnly;

    public override bool PreProcessMessage(ref Message msg)
    {
        // Swallowing the key-down also stops TranslateMessage from producing its character.
        if (HardwareOnly && msg.Msg is UiNative.WM_KEYDOWN or UiNative.WM_SYSKEYDOWN && !InputOrigin.CurrentMessageIsHardware())
            return true;
        return base.PreProcessMessage(ref msg);
    }
}
