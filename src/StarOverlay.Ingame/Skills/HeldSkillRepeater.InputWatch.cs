using System;
using System.Collections.Generic;
using HarmonyLib;
using Panda.ZGame;
using Panda.ZInput;
using StarOverlay.Ingame.Protocol;
using UnityEngine;

namespace StarOverlay.Ingame.Skills;

static partial class HeldSkillRepeater
{
    /// <summary>
    /// A skill key action of the game (an action the game itself handed to processAttacksPressed, so one of its skill keys): the event type it came with, and the watch for "the game says it is
    /// down, but no hold of it exists" (the game did not handle its key down: the input was blocked at that moment, or a lag).
    /// </summary>
    sealed partial class KeyWatch
    {
        public EInputActionEventType EventType;
        public float DownSince = -1f; // since when it is down without a hold (-1: it is not)
        public float NextTry;         // a stand-in press the game turned down is tried again only after this
        public bool Blocked;          // a stand-in press fired a skill that is not switched on and made no hold: not again until the key is let go (a real key down fires it once too)
        public string Result = "";    // what was done at the last look (development log)
        public float LogAt;           // development log: one line every half second while the key is down without a hold
        public Bound[] Bindings = Array.Empty<Bound>(); // the keys the game's CURRENT key setting binds to the action (read again every second)
        public float BindingsAt = -10f;
    }

    /// <summary>A key or mouse button the game's current key setting binds to an action, with the modifier key it needs (0: none).</summary>
    sealed class Bound
    {
        public bool Mouse;
        public KeyCode Key;   // the Unity key (a mouse button: Mouse0...)
        public int Vk;        // the Windows virtual key of the same key (0: unknown)
        public int Modifier;  // the modifier key of the binding as a Unity key code (0: none, 306: left Ctrl)
    }

    const float UnhandledDelay = 0.2f;  // the key must be down without a hold this long before the press is made for the game
    const float UnhandledRetry = 0.5f;  // ... and a press the game turned down is made again only after this
    static readonly Dictionary<int, KeyWatch> AttackActions = new();
    // whether the element ids of the game's bindings are Unity's key codes (keyboard) / mouse button numbers (mouse): proved on real key downs (0: not yet, 1: yes, -1: no). Until it is
    // proved, the physical keys are not looked at for that device, so a key setting read wrongly can never press another skill
    static int _keyIdsOk;
    static int _mouseIdsOk;
    static bool _wasFocused = true;
    static bool _bindingsOff;    // the game's key setting cannot be read in this version of the game (a name it had is gone): not read again, only the game's own input is asked

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern short GetAsyncKeyState(int vKey);
    static bool _injecting;      // our stand-in press of a key the game did not handle runs now
    static bool _injectFired;    // ... and the game fired a skill in it
    static int _injectSkill;     // ... which skill (0: not readable)
    static int _injectFailures;
    static PlayerInputController _gameController; // the game's input controller, as it was given to the last real key down
    static System.Reflection.MethodInfo _processPressed;

    /// <summary>
    /// A real key down the game handed to its skill key handler: its action is one of the game's skill key actions (the game's own registration, whichever key the player bound to it).
    /// Only the action id and the event type are kept; which key is down and which slot the action presses are asked of the game every time.
    /// </summary>
    static void LearnAttackAction(PlayerInputController controller, InputActionEventArgs args)
    {
        try
        {
            _gameController = controller;
            if (args == null) return;
            var action = args.ActionId;
            if (action == 0 || AttackActions.Count >= 32 && !AttackActions.ContainsKey(action)) return;
            if (!AttackActions.TryGetValue(action, out var watch)) AttackActions[action] = watch = new KeyWatch();
            watch.EventType = args.EventType;
            ProveKeyIds(action, watch, args.LastTriggerDevice);
        }
        catch (Exception)
        {
        }
    }

    /// <summary>
    /// On a real key down from the keyboard (or a mouse button) the key the player pressed must be one the game's current setting binds to the action, read as a Unity key code (a mouse button
    /// number): that proves how the game's element ids are to be read. A key down where none of them is down disproves it, and the physical keys are not used for that device.
    /// </summary>
    static void ProveKeyIds(int action, KeyWatch watch, EInputDeviceType device)
    {
        if (device != EInputDeviceType.Keyboard && device != EInputDeviceType.Mouse) return;
        var mouse = device == EInputDeviceType.Mouse;
        if ((mouse ? _mouseIdsOk : _keyIdsOk) != 0) return;
        if (_bindingsOff || !ZInputManager.IsCreated) return;
        ReadBindings(ZInputManager.Instance, action, watch, true);
        var any = false;
        var down = false;
        foreach (var bound in watch.Bindings)
        {
            if (bound.Mouse != mouse) continue;
            any = true;
            if (Input.GetKey(bound.Key) || Input.GetKeyDown(bound.Key)) down = true;
        }

        if (!any) return;
        if (mouse) _mouseIdsOk = down ? 1 : -1;
        else _keyIdsOk = down ? 1 : -1;
        DevProveKeyIds(action, watch, down, mouse);
    }

    /// <summary>The keys the game's current key setting (its active control scheme) binds to the action, read again when the last read is older than a second.</summary>
    static void ReadBindings(ZInputManager input, int action, KeyWatch watch, bool force = false)
    {
        var now = Time.realtimeSinceStartup;
        if (!force && now - watch.BindingsAt < 1f) return;
        watch.BindingsAt = now;
        try
        {
            var list = input.GetInputBindingList(input.GetActiveFirstSchemeId(), action);
            var bindings = new List<Bound>();
#if DEV_TOOLS
            var text = "";
#endif
            if (list != null)
                for (var i = 0; i < list.Count; i++)
                {
                    var context = list[i];
                    if (context == null) continue;
                    foreach (var elements in new[] { context.KeyBoardElements, context.GamePadElements })
                    {
                        if (elements == null) continue;
                        for (var j = 0; j < elements.Count; j++)
                        {
                            var single = elements[j];
                            if (single == null) continue;
                            var id = single.ElementId;
                            Bound bound = null;
                            if (single.DeviceType == EInputDeviceType.Keyboard && id > 0 && id < (int)KeyCode.Mouse0)
                                bound = new Bound { Key = (KeyCode)id, Vk = VirtualKey((KeyCode)id), Modifier = single.ModifierElementId };
                            else if (single.DeviceType == EInputDeviceType.Mouse && id >= 0 && id <= 6)
                                bound = new Bound { Mouse = true, Key = KeyCode.Mouse0 + id, Vk = id switch { 0 => 0x01, 1 => 0x02, 2 => 0x04, 3 => 0x05, 4 => 0x06, _ => 0 }, Modifier = single.ModifierElementId };
#if DEV_TOOLS
                            text += $"{(text.Length > 0 ? " " : "")}{single.DeviceType}:{id}{(single.ModifierElementId != 0 ? "+mod" + single.ModifierElementId : "")}";
#endif
                            if (bound != null) bindings.Add(bound);
                        }
                    }
                }

            watch.Bindings = bindings.ToArray();
#if DEV_TOOLS
            watch.BindingText = text.Length > 0 ? text : "none";
#endif
        }
        catch (Exception e)
        {
            watch.Bindings = Array.Empty<Bound>();
#if DEV_TOOLS
            watch.BindingText = "unreadable: " + e.Message;
#else
            _ = e;
#endif
        }
    }

    static bool AsyncDown(int vk) => vk != 0 && (GetAsyncKeyState(vk) & 0x8000) != 0;

    static bool KeyDown(KeyCode key, int vk) => Input.GetKey(key) || AsyncDown(vk);

    /// <summary>
    /// Whether a key the game's current setting binds to the action is physically down (with the modifier the binding needs; a binding without one does not count while Ctrl is down). Only for a
    /// device whose element ids were proved to be read rightly. Windows is asked as well as Unity: after the game window got the focus back, Unity does not know a key that went down before.
    /// </summary>
    static bool PhysicalDown(KeyWatch watch, bool anyKey = true)
    {
        if (watch.Bindings.Length == 0) return false;
        bool? ctrl = null;
        foreach (var bound in watch.Bindings)
        {
            if ((bound.Mouse ? _mouseIdsOk : _keyIdsOk) != 1) continue;
            if (!(anyKey && Input.GetKey(bound.Key)) && !AsyncDown(bound.Vk)) continue; // Unity knows of no key at all: only Windows is asked
            ctrl ??= KeyDown(KeyCode.LeftControl, 0xA2) || KeyDown(KeyCode.RightControl, 0xA3);
            var modifierOk = bound.Modifier switch
            {
                0 => ctrl == false,
                (int)KeyCode.LeftControl or (int)KeyCode.RightControl => ctrl == true, // either Ctrl counts
                _ => bound.Modifier < (int)KeyCode.Mouse0 && KeyDown((KeyCode)bound.Modifier, VirtualKey((KeyCode)bound.Modifier)),
            };
            if (modifierOk) return true;
        }

        return false;
    }

    /// <summary>The Windows virtual key of a Unity key (0 when it is not known; then only Unity is asked).</summary>
    static int VirtualKey(KeyCode key)
    {
        if (key >= KeyCode.A && key <= KeyCode.Z) return 0x41 + (key - KeyCode.A);
        if (key >= KeyCode.Alpha0 && key <= KeyCode.Alpha9) return 0x30 + (key - KeyCode.Alpha0);
        if (key >= KeyCode.Keypad0 && key <= KeyCode.Keypad9) return 0x60 + (key - KeyCode.Keypad0);
        if (key >= KeyCode.F1 && key <= KeyCode.F15) return 0x70 + (key - KeyCode.F1);
        return key switch
        {
            KeyCode.Space => 0x20, KeyCode.Tab => 0x09, KeyCode.Return => 0x0D, KeyCode.Backspace => 0x08, KeyCode.CapsLock => 0x14,
            KeyCode.UpArrow => 0x26, KeyCode.DownArrow => 0x28, KeyCode.LeftArrow => 0x25, KeyCode.RightArrow => 0x27,
            KeyCode.Insert => 0x2D, KeyCode.Delete => 0x2E, KeyCode.Home => 0x24, KeyCode.End => 0x23, KeyCode.PageUp => 0x21, KeyCode.PageDown => 0x22,
            KeyCode.LeftShift => 0xA0, KeyCode.RightShift => 0xA1, KeyCode.LeftControl => 0xA2, KeyCode.RightControl => 0xA3, KeyCode.LeftAlt => 0xA4, KeyCode.RightAlt => 0xA5,
            KeyCode.BackQuote => 0xC0, KeyCode.Minus => 0xBD, KeyCode.Equals => 0xBB, KeyCode.LeftBracket => 0xDB, KeyCode.RightBracket => 0xDD, KeyCode.Backslash => 0xDC,
            KeyCode.Semicolon => 0xBA, KeyCode.Quote => 0xDE, KeyCode.Comma => 0xBC, KeyCode.Period => 0xBE, KeyCode.Slash => 0xBF,
            KeyCode.KeypadPeriod => 0x6E, KeyCode.KeypadDivide => 0x6F, KeyCode.KeypadMultiply => 0x6A, KeyCode.KeypadMinus => 0x6D, KeyCode.KeypadPlus => 0x6B, KeyCode.KeypadEnter => 0x0D,
            _ => 0,
        };
    }

    /// <summary>Whether the game's input says the action is down now (its own key setting decides which key that is).</summary>
    static bool GameButton(int action)
    {
        try
        {
            return action != 0 && ZInputManager.IsCreated && ZInputManager.Instance.GetButton(action);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>The action is down: the game's input says so, or a key its current setting binds to it is physically down.</summary>
    static bool ActionDown(int action)
    {
        if (GameButton(action)) return true;
        return AttackActions.TryGetValue(action, out var watch) && PhysicalDown(watch);
    }

    static bool HasHold(int action)
    {
        foreach (var hold in Held)
            if (hold.ActionId == action && !hold.Stale) return true; // a stale hold does not count: a fresh press is made for it
        return false;
    }

    /// <summary>
    /// Every frame (while "연속 입력" is on and the game has the focus): a skill key action the game's input says is down, but of which no hold exists, means the game did not handle its key down
    /// (the input was blocked at that very moment: loading, a cut scene, a window, a state without actions, or a lag). After a short moment the game's own key down handler is called once for it,
    /// with an event the game's way (its action and the game's current processor of it), so the hold comes about the usual way and the game decides the slot and the skill. Nothing is asked of
    /// the game while no key at all is down.
    /// </summary>
    static void WatchUnhandledKeys()
    {
        if (AttackActions.Count == 0) return;
        var now = Time.realtimeSinceStartup;
        var focused = Application.isFocused;
        var focusBack = focused && !_wasFocused;
        _wasFocused = focused;
        if (!_active || _skills.Count == 0 || !focused || !ZInputManager.IsCreated)
        {
            foreach (var watch in AttackActions.Values) ResetWatch(watch);
            return;
        }

        ZInputManager input;
        try
        {
            input = ZInputManager.Instance;
        }
        catch (Exception)
        {
            return;
        }

        if (input == null) return;
        var anyKey = Input.anyKey;
        DevFocusBack(focusBack, input, anyKey);
        var pressed = false;
        foreach (var pair in AttackActions)
        {
            var action = pair.Key;
            var watch = pair.Value;
            if (!_bindingsOff && (anyKey || focusBack)) // with no key down nothing is asked with them, but for a key held since before the focus came back
                try
                {
                    ReadBindings(input, action, watch); // the game's current key setting (a change in the settings is seen within a second)
                }
                catch (Exception e)
                {
                    // a name missing in this version of the game throws at the call, outside the catch in ReadBindings: without this the whole frame of the agent (messages, windows) would stop here
                    _bindingsOff = true;
                    Trouble("the key setting cannot be read: " + e.Message);
                }

            var gameDown = false;
            if (anyKey)
                try
                {
                    gameDown = input.GetButton(action);
                }
                catch (Exception)
                {
                }

            // the game's input does not know a key that went down while the game was blocked or had no focus (it waits for a new key down): the keys its setting binds to the action are asked too
            var physicalDown = !gameDown && PhysicalDown(watch, anyKey);
            if (!gameDown && !physicalDown)
            {
                ResetWatch(watch);
                continue;
            }

            if (HasHold(action))
            {
                watch.DownSince = -1f;
                continue;
            }

            if (watch.DownSince < 0f)
            {
                watch.DownSince = now;
                watch.Result = "waiting " + UnhandledDelay + " s";
            }

            if (pressed) watch.Result = "waiting for the next frame";
            else if (watch.Blocked) watch.Result = "a skill that is not switched on went out without a hold: not again until the key is let go";
            else if (now - watch.DownSince >= UnhandledDelay && now >= watch.NextTry)
            {
                watch.NextTry = now + UnhandledRetry;
                watch.Result = PressForGame(input, action, watch, gameDown);
                pressed = true; // one a frame
            }

            DevUnhandledLog(now, action, watch, gameDown, physicalDown, input, anyKey);
        }
    }

    static void ResetWatch(KeyWatch watch)
    {
        watch.DownSince = -1f;
        watch.Blocked = false;
        watch.NextTry = 0f;
        watch.LogAt = 0f;
    }


    /// <summary>Why the game would not take a key now (its input is off, a text input has the focus, the cursor is out for a mouse button): null when it would.</summary>
    static string InputClosed(ZInputManager input, PlayerInputController controller, NewInputAction action, bool gameDown)
    {
        if (!input.Enabled) return "the game's input is off (loading, a move, a fade, a story window)"; // EnableInput(false, source): the game's own block of all input
        if (!gameDown && !input.InputControlSchemeService.IsActionCanUse(action.ActionId)) return "the game's current input scheme does not use the action";
        if (controller.IgnoreKeyboard) return "the game ignores the keyboard";
        if (controller.isFocusUI_) return "a window of the game has the input focus";
        var selected = UnityEngine.EventSystems.EventSystem.current?.currentSelectedGameObject;
        if (selected != null)
        {
            var tmp = selected.GetComponent<TMPro.TMP_InputField>();
            if (tmp != null && tmp.isFocused) return "a text input has the focus";
            var field = selected.GetComponent<UnityEngine.UI.InputField>();
            if (field != null && field.isFocused) return "a text input has the focus";
        }

        if (Cursor.visible && (action.IsTriggeredByDevice(EInputDeviceType.Mouse) || MouseBindingDown(action.ActionId))) return "a mouse button while the cursor is shown";
        return null;
    }

    /// <summary>A mouse button the game binds to the action is physically down.</summary>
    static bool MouseBindingDown(int action)
    {
        if (!AttackActions.TryGetValue(action, out var watch)) return false;
        foreach (var bound in watch.Bindings)
            if (bound.Mouse && KeyDown(bound.Key, bound.Vk)) return true;
        return false;
    }

    static string PressForGame(ZInputManager input, int action, KeyWatch watch, bool gameDown)
    {
        var controller = _gameController;
        if (controller == null) return "not pressed: the game's input controller is not known yet";
        string closed;
        InputActionEventArgs args = null;
        try
        {
            var inputAction = input.InputActionService?.GetAction(action);
            var processor = inputAction?.ActionProcessor;
            closed = inputAction == null || processor == null ? "the game has no processor for the action" : InputClosed(input, controller, inputAction, gameDown);
            if (closed == null) args = new InputActionEventArgs(action, processor, watch.EventType);
        }
        catch (Exception e)
        {
            closed = "unreadable: " + e.Message;
        }

        if (closed != null) return "not pressed for the game: " + closed;

        var slot = 0;
        string failed = null;
        _injecting = true;
        _injectFired = false;
        _injectSkill = 0;
        try
        {
            _processPressed ??= AccessTools.Method(typeof(PlayerInputController), "processAttacksPressed");
            _processPressed.Invoke(controller, new object[] { args });
            _injectFailures = 0;
            slot = controller.AttackPressIdx;
        }
        catch (Exception e)
        {
            failed = (e.InnerException ?? e).Message;
            if (++_injectFailures >= MaxFailures) Trouble("the press of a key the game did not handle failed: " + failed); // tried again after UnhandledRetry: a lag or a scene change does not stop it for good
        }
        finally
        {
            _injecting = false;
            _pressInProgress = false;
        }

        var made = false;
        foreach (var hold in Held)
        {
            if (hold.ActionId != action) continue;
            hold.ByGame = true; // it lasts while the action is down (the game's input, or a key the game's setting binds to it)
            hold.Keys = Array.Empty<KeyCode>();
            made = true;
        }

        // a skill went out but nothing holds (in a lag the game may not mark the key as pressed): a switched-on skill is pressed again every UnhandledRetry while the key is down, as a repeat would;
        // one that is not switched on (or not readable) is not pressed again until the key is let go, so a skill the player did not choose is never repeated
        if (!made && _injectFired && !(_injectSkill > 0 && _skills.Contains(_injectSkill))) watch.Blocked = true;
        if (failed != null) return "the press for the game failed: " + failed;
        var result = $"키가 눌려 있는데 게임이 누름을 처리하지 않아 대신 처리함 (칸 {slot}): hold {(made ? "made" : "not made")}, a skill was fired {_injectFired}{(watch.Blocked ? ", not tried again until the key is let go" : "")}";
        DevPressForGame(result, action, gameDown);
        return result;
    }
}
