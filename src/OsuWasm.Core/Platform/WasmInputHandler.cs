using osu.Framework.Input.Handlers;
using osu.Framework.Input.StateChanges;
using osu.Framework.Platform;
using osuTK;
using osuTK.Input;

namespace OsuWasm.Core.Platform;

public sealed class WasmInputHandler : InputHandler
{
    private readonly object keyLock = new();
    private readonly HashSet<Key> pressedKeys = [];

    public override bool IsActive => true;

    public override bool Initialize(GameHost host)
    {
        return base.Initialize(host);
    }

    public void EnqueuePointerMove(float x, float y)
    {
        PendingInputs.Enqueue(new MousePositionAbsoluteInput { Position = new Vector2(x, y) });
    }

    public void EnqueueMouseButton(int button, bool down)
    {
        MouseButton mb = button switch
        {
            0 => MouseButton.Left,
            1 => MouseButton.Middle,
            2 => MouseButton.Right,
            3 => MouseButton.Button1,
            4 => MouseButton.Button2,
            _ => MouseButton.Left
        };
        PendingInputs.Enqueue(new MouseButtonInput(mb, down));
    }

    public void EnqueueScroll(float deltaX, float deltaY, bool isPrecise = false)
    {
        PendingInputs.Enqueue(new MouseScrollRelativeInput
        {
            Delta = new Vector2(deltaX, deltaY),
            IsPrecise = isPrecise
        });
    }

    public void EnqueueKey(string code, bool down)
        => EnqueueKey(code, null, down);

    public void EnqueueKey(
        string? code,
        string? keyName,
        bool down,
        bool? ctrl = null,
        bool? alt = null,
        bool? shift = null,
        bool? meta = null)
    {
        bool mapped = (!string.IsNullOrEmpty(code) && !string.Equals(code, "Unidentified", StringComparison.Ordinal) && TryMapKey(code, out Key key))
            || TryMapKeyName(keyName, out key);

        if (!mapped)
        {
            if (ctrl.HasValue && alt.HasValue && shift.HasValue && meta.HasValue)
                SyncModifiers(ctrl.Value, alt.Value, shift.Value, meta.Value);
            return;
        }

        lock (keyLock)
        {
            if (down)
            {
                if (ctrl.HasValue && alt.HasValue && shift.HasValue && meta.HasValue)
                {
                    ReconcileModifiersLocked(
                        ctrl.Value || isCtrlKey(key),
                        alt.Value || isAltKey(key),
                        shift.Value || isShiftKey(key),
                        meta.Value || isMetaKey(key));
                }

                if (pressedKeys.Add(key))
                    PendingInputs.Enqueue(new KeyboardKeyInput(key, true));
            }
            else
            {
                if (pressedKeys.Remove(key))
                    PendingInputs.Enqueue(new KeyboardKeyInput(key, false));

                if (ctrl.HasValue && alt.HasValue && shift.HasValue && meta.HasValue)
                    ReconcileModifiersLocked(ctrl.Value, alt.Value, shift.Value, meta.Value);
            }
        }
    }

    public void SyncModifiers(bool ctrl, bool alt, bool shift, bool meta)
    {
        lock (keyLock)
            ReconcileModifiersLocked(ctrl, alt, shift, meta);
    }

    public void ReleaseAllKeys()
    {
        lock (keyLock)
        {
            if (pressedKeys.Count == 0)
                return;

            foreach (Key key in pressedKeys)
                PendingInputs.Enqueue(new KeyboardKeyInput(key, false));
            pressedKeys.Clear();
        }
    }

    private void ReconcileModifiersLocked(bool ctrl, bool alt, bool shift, bool meta)
    {
        if (!ctrl)
        {
            ReleaseIfPressedLocked(Key.ControlLeft);
            ReleaseIfPressedLocked(Key.ControlRight);
        }

        if (!alt)
        {
            ReleaseIfPressedLocked(Key.AltLeft);
            ReleaseIfPressedLocked(Key.AltRight);
        }

        if (!shift)
        {
            ReleaseIfPressedLocked(Key.ShiftLeft);
            ReleaseIfPressedLocked(Key.ShiftRight);
        }

        if (!meta)
        {
            ReleaseIfPressedLocked(Key.WinLeft);
            ReleaseIfPressedLocked(Key.WinRight);
        }
    }

    private void ReleaseIfPressedLocked(Key key)
    {
        if (pressedKeys.Remove(key))
            PendingInputs.Enqueue(new KeyboardKeyInput(key, false));
    }

    private static bool isCtrlKey(Key key) => key is Key.ControlLeft or Key.ControlRight;
    private static bool isAltKey(Key key) => key is Key.AltLeft or Key.AltRight;
    private static bool isShiftKey(Key key) => key is Key.ShiftLeft or Key.ShiftRight;
    private static bool isMetaKey(Key key) => key is Key.WinLeft or Key.WinRight;

    private static bool TryMapKey(string code, out Key key)
    {
        if (code.Length == 4 && code.StartsWith("Key", StringComparison.Ordinal))
        {
            char c = code[3];
            if (c is >= 'A' and <= 'Z')
            {
                key = Key.A + (c - 'A');
                return true;
            }
        }

        if (code.Length == 6 && code.StartsWith("Digit", StringComparison.Ordinal))
        {
            char d = code[5];
            if (d is >= '0' and <= '9')
            {
                key = Key.Number0 + (d - '0');
                return true;
            }
        }

        key = code switch
        {
            "Space" => Key.Space,
            "Enter" => Key.Enter,
            "NumpadEnter" => Key.KeypadEnter,
            "Escape" => Key.Escape,
            "Backspace" => Key.BackSpace,
            "Tab" => Key.Tab,
            "ShiftLeft" => Key.ShiftLeft,
            "ShiftRight" => Key.ShiftRight,
            "ControlLeft" => Key.ControlLeft,
            "ControlRight" => Key.ControlRight,
            "AltLeft" => Key.AltLeft,
            "AltRight" => Key.AltRight,
            "ArrowUp" => Key.Up,
            "ArrowDown" => Key.Down,
            "ArrowLeft" => Key.Left,
            "ArrowRight" => Key.Right,
            "Minus" => Key.Minus,
            "Equal" => Key.Plus,
            "BracketLeft" => Key.BracketLeft,
            "BracketRight" => Key.BracketRight,
            "Backslash" => Key.BackSlash,
            "IntlBackslash" => Key.NonUSBackSlash,
            "IntlRo" => Key.Slash,
            "IntlYen" => Key.BackSlash,
            "Semicolon" => Key.Semicolon,
            "Quote" => Key.Quote,
            "Comma" => Key.Comma,
            "Period" => Key.Period,
            "Slash" => Key.Slash,
            "Backquote" => Key.Tilde,
            "MetaLeft" or "OSLeft" => Key.WinLeft,
            "MetaRight" or "OSRight" => Key.WinRight,
            "Numpad0" => Key.Keypad0,
            "Numpad1" => Key.Keypad1,
            "Numpad2" => Key.Keypad2,
            "Numpad3" => Key.Keypad3,
            "Numpad4" => Key.Keypad4,
            "Numpad5" => Key.Keypad5,
            "Numpad6" => Key.Keypad6,
            "Numpad7" => Key.Keypad7,
            "Numpad8" => Key.Keypad8,
            "Numpad9" => Key.Keypad9,
            "NumpadAdd" => Key.KeypadAdd,
            "NumpadSubtract" => Key.KeypadSubtract,
            "NumpadMultiply" => Key.KeypadMultiply,
            "NumpadDivide" => Key.KeypadDivide,
            "NumpadDecimal" or "NumpadComma" => Key.KeypadDecimal,
            _ => MapCommonKeyIdentifier(code)
        };
        return key != Key.Unknown;
    }

    private static bool TryMapKeyName(string? keyName, out Key key)
    {
        if (string.IsNullOrEmpty(keyName))
        {
            key = Key.Unknown;
            return false;
        }

        if (keyName.Length == 1)
        {
            char ch = keyName[0];
            if (ch is >= 'a' and <= 'z')
            {
                key = Key.A + (ch - 'a');
                return true;
            }
            if (ch is >= 'A' and <= 'Z')
            {
                key = Key.A + (ch - 'A');
                return true;
            }
            if (ch is >= '0' and <= '9')
            {
                key = Key.Number0 + (ch - '0');
                return true;
            }

            key = ch switch
            {
                ' ' => Key.Space,
                '-' or '_' => Key.Minus,
                '=' or '+' => Key.Plus,
                '[' or '{' => Key.BracketLeft,
                ']' or '}' => Key.BracketRight,
                '\\' or '|' => Key.BackSlash,
                ';' or ':' => Key.Semicolon,
                '\'' or '"' => Key.Quote,
                ',' or '<' => Key.Comma,
                '.' or '>' => Key.Period,
                '/' or '?' => Key.Slash,
                '`' or '~' => Key.Tilde,
                _ => Key.Unknown
            };
            return key != Key.Unknown;
        }

        key = keyName switch
        {
            "Escape" or "Esc" => Key.Escape,
            "ArrowUp" or "Up" => Key.Up,
            "ArrowDown" or "Down" => Key.Down,
            "ArrowLeft" or "Left" => Key.Left,
            "ArrowRight" or "Right" => Key.Right,
            "Enter" => Key.Enter,
            "Backspace" => Key.BackSpace,
            "Tab" => Key.Tab,
            "Del" => Key.Delete,
            "Control" => Key.ControlLeft,
            "Shift" => Key.ShiftLeft,
            "Alt" => Key.AltLeft,
            "AltGraph" => Key.AltRight,
            "Meta" => Key.WinLeft,
            _ => MapCommonKeyIdentifier(keyName)
        };
        return key != Key.Unknown;
    }

    private static Key MapCommonKeyIdentifier(string identifier) => identifier switch
    {
        "F1" => Key.F1,
        "F2" => Key.F2,
        "F3" => Key.F3,
        "F4" => Key.F4,
        "F5" => Key.F5,
        "F6" => Key.F6,
        "F7" => Key.F7,
        "F8" => Key.F8,
        "F9" => Key.F9,
        "F10" => Key.F10,
        "F11" => Key.F11,
        "F12" => Key.F12,
        "F13" => Key.F13,
        "F14" => Key.F14,
        "F15" => Key.F15,
        "F16" => Key.F16,
        "F17" => Key.F17,
        "F18" => Key.F18,
        "F19" => Key.F19,
        "F20" => Key.F20,
        "F21" => Key.F21,
        "F22" => Key.F22,
        "F23" => Key.F23,
        "F24" => Key.F24,
        "Insert" => Key.Insert,
        "Delete" => Key.Delete,
        "Home" => Key.Home,
        "End" => Key.End,
        "PageUp" => Key.PageUp,
        "PageDown" => Key.PageDown,
        "CapsLock" => Key.CapsLock,
        "NumLock" => Key.NumLock,
        "ScrollLock" => Key.ScrollLock,
        "PrintScreen" => Key.PrintScreen,
        "Pause" => Key.Pause,
        "ContextMenu" => Key.Menu,
        "MediaTrackPrevious" => Key.TrackPrevious,
        "MediaTrackNext" => Key.TrackNext,
        "MediaPlayPause" => Key.PlayPause,
        "MediaStop" => Key.Stop,
        "AudioVolumeMute" => Key.Mute,
        "AudioVolumeUp" => Key.VolumeUp,
        "AudioVolumeDown" => Key.VolumeDown,
        _ => Key.Unknown
    };
}
