using System;
using System.Collections.Generic;
using HarmonyLib;
using Panda.ZGame;
using Panda.ZInput;
using StarOverlay.Ingame.Protocol;
using UnityEngine;

namespace StarOverlay.Ingame.Skills;

/// <summary>
/// Plugin "연속 입력": while the key of a skill the player chose is held, the game's own "fire this skill" call is made again at an interval.
/// The game decides every time whether the skill can be used (cooldown, animation) and keeps its own input cache, exactly as for a key press.
/// No key is simulated and nothing is sent to the server by us. It does nothing until the service says the plugin is loaded, and it stops
/// when the key is let go, the game loses the focus or a call fails.
/// Several keys can be held: the key pressed last decides. While it is held only it is repeated (nothing, when it is a skill that is not switched on);
/// when it is let go, the key held before it carries on.
/// </summary>
static class HeldSkillRepeater
{
    const float MaxHoldSeconds = 120f;
    const int MaxFailures = 3;

    static readonly object Gate = new();
    static HashSet<int> _skills = new();
    static int _interval = RepeatDto.DefaultInterval;
    static float _earlyWindow = 0.5f; // seconds after each input of the repeat (one every interval) in which the pre-input tries at every frame; every input starts it again
    static float _inputAt;            // when the last input of the repeat was made (the schedule of the interval, not the tries of the pre-input)
    static bool _retry;               // the last try was turned down inside the window: the next frame tries again
    static bool _early = true;  // the pre-input: a repeat the game turned down is tried again at the next frame (the settings window switches it)
    static bool _repeatTaken;   // set by updateSlotPress while our own repeat is made: the game found the skill usable
    static int _earlyTries;     // repeats the game turned down in a row for the key that decides (they are tried again at the next frame, not one interval later)
#if DEV_TOOLS
    static float _earlyFirstAt;
    static int _earlyCalls;
    static long _earlyTicks;
    static float _earlyLogAt;
#endif
    static bool _active;           // the plugin "연속 입력" is on (its repeat and its conditional rules work)
    static bool _combat;           // the plugin "전투 개선" is on (its fixed forms work)
    static bool _patched;
    static bool _off;          // switched off after failures
    static int _failures;
    static PipeLink _link;

    static bool _pressInProgress;   // inside the game's handling of a real key press
    static SkillControlData _lastFire;
    static bool _repeating;         // our own call runs: the patches ignore it

    /// <summary>A skill key that is down now: what is needed to fire it again, and whether the player switched it on.</summary>
    sealed class Hold
    {
        public ZSkillInputMgr Mgr;
        public SkillControlData Data;
        public object Controller; // a PlayerInputController (kept as object: its base type lives in an assembly the agent does not reference); what the game was given for this key down: handing it over again makes the game find the skill the key means NOW
        public object Args;       // the InputActionEventArgs of that key down
        public int Slot;
        public int ActionId; // the key's action of its key down: the key up of the same action ends the hold
        public int Skill;
        public bool Repeat;
        public float Since;
        public KeyCode[] Keys = Array.Empty<KeyCode>(); // the physical keys / mouse buttons that went down with this press: the hold lasts only while one of them is down
        public float NoKeySince = -1f;
        public bool Noted; // development log: why this hold does not repeat was told once
        public bool ByGame; // made by our stand-in press (the game had not handled the key down): it lasts while the game's input says its action is down
    }

    /// <summary>
    /// A skill key action of the game (an action the game itself handed to processAttacksPressed, so one of its skill keys): the event type it came with, and the watch for "the game says it is
    /// down, but no hold of it exists" (the game did not handle its key down: the input was blocked at that moment, or a lag).
    /// </summary>
    sealed class KeyWatch
    {
        public EInputActionEventType EventType;
        public float DownSince = -1f; // since when it is down without a hold (-1: it is not)
        public float NextTry;         // a stand-in press the game turned down is tried again only after this
        public bool Blocked;          // a stand-in press fired a skill but made no hold: not again until the key is let go
        public string Result = "";    // what was done at the last look (development log)
        public float LogAt;           // development log: one line every half second while the key is down without a hold
        public Bound[] Bindings = Array.Empty<Bound>(); // the keys the game's CURRENT key setting binds to the action (read again every second)
        public float BindingsAt = -10f;
#if DEV_TOOLS
        public string BindingText = ""; // the key setting as text, for the development log only
#endif
    }

    /// <summary>A key or mouse button the game's current key setting binds to an action, with the modifier key it needs (0: none).</summary>
    sealed class Bound
    {
        public bool Mouse;
        public KeyCode Key;   // the Unity key (a mouse button: Mouse0...)
        public int Vk;        // the Windows virtual key of the same key (0: unknown)
        public int Modifier;  // the game's modifier of the binding (0: none, 1: Ctrl, else a key)
    }

    const float UnhandledDelay = 0.2f;  // the key must be down without a hold this long before the press is made for the game
    const float UnhandledRetry = 0.5f;  // ... and a press the game turned down is made again only after this
    static readonly Dictionary<int, KeyWatch> AttackActions = new();
    // whether the element ids of the game's bindings are Unity's key codes (keyboard) / mouse button numbers (mouse): proved on real key downs (0: not yet, 1: yes, -1: no). Until it is
    // proved, the physical keys are not looked at for that device, so a key setting read wrongly can never press another skill
    static int _keyIdsOk;
    static int _mouseIdsOk;
    static bool _wasFocused = true;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern short GetAsyncKeyState(int vKey);
    static bool _injecting;      // our stand-in press of a key the game did not handle runs now
    static bool _injectFired;    // ... and the game fired a skill in it
    static int _injectFailures;
    static PlayerInputController _gameController; // the game's input controller, as it was given to the last real key down
    static System.Reflection.MethodInfo _processPressed;

    /// <summary>"If skill D (a derived form) is showing in its slot, a press of skill A (any of its forms) is turned into a press of that slot."</summary>
    sealed class Rule
    {
        public int Buff; // a rule by a buff: only while the player's own character has this buff (its table id); 0: a rule by a skill
        public int Stacks = 1; // ... with at least this many stacks
        public List<int> D = new(); // the skills that may go out in place of A, in the order they are tried (a rule by a skill has one; a rule by a buff may list a skill and its derived form)
        public HashSet<int> A = new();
    }

    // what is learned from the keys that went through: the slot and the skill id (the game's real one, a combo changes it) of a skill's data object
    static readonly Dictionary<long, int> SlotOfData = new();
    static readonly Dictionary<long, int> SkillOfData = new();
    static readonly Dictionary<int, int> SkillOfSlot = new(); // the skill a slot had when the game last took a press of it (for a press the game turns down before it looks for the skill)
    static object _pressController; // the controller and the key event of the key down that is being handled
    static object _pressArgs;
    static System.Reflection.MethodInfo _processAttacks;
    static bool _skipped;        // a repeat found that the slot now holds a skill that is not switched on
    static System.Reflection.PropertyInfo _rowProperty;
    static System.Reflection.PropertyInfo _idProperty;

    static readonly List<Hold> Held = new(); // in the order the keys were pressed: the last one decides
    static readonly List<Hold> PressHolds = new(); // the holds made while the game handled the key that was just pressed
    static Hold _target;                     // the key that was repeated at the last look
    static float _next;
    static KeyCode[] _allKeys;

    static readonly Dictionary<int, float> Reported = new();

    static List<Rule> _rules = new();
#if DEV_TOOLS
    static string _lastAirLog = "";
    static string _lastReadyLog = "";
#endif
    static bool _firingCondition;  // our own fire of a condition skill runs: the patches let it through
    static bool _condTried;        // a condition skill was fired instead of the skill that was about to go out (in the try that is made now)
    static bool _condFired;        // ... and the game took it
    static float _condFailSince;   // since when the game has turned the condition skill down in a row (0: it has not)
    static HashSet<int> _airSkills = new();      // the skill numbers (all forms) that are played in their sky form also on the ground
    static HashSet<int> _groundSkills = new();   // the skill numbers (all forms) that are played in their ground form also in the air
    static float _groundStageUntil;              // the "on the ground" stage condition of the player answers yes (once) until then: a fraction of a second after such a skill starts
    static float _stageUntil;                    // the "on the ground" stage condition of the player answers no (once) until then: a fraction of a second after such a skill starts
#if DEV_TOOLS
    static string _fireBefore = "";
    static float _playWindowUntil;               // after an air skill was fired the game's play steps are logged for 1.5 s
#endif
    static bool _spoofInFire;                    // the fire of such a skill runs now: the game's check "may it be played in the air" says yes
    static int _checkAsked;                      // ... how many times it asked, and the first value it really gave
    static bool _checkWas;
    static System.Reflection.MethodInfo _inSkyMethod;
    static bool _airPatched;
    static volatile bool _noCounterFollowUp;     // "공중 반격 후속 끄기": the follow-up of 공중 반격 (stage 3 of 141901) is not chosen
    static bool _counterPatched;
    const int CounterStages = 141901;            // 공중 반격's stage group
    const int CounterFollowUpStage = 3;          // its follow-up (the jump back), set by the step that checks 용기 and another resource
    static float _condLastTryAt;   // when a condition skill was last fired (a turned-down streak that is older than half a second is over)

    /// <summary>The service told the chosen skills (called on the game's main thread).</summary>
    public static void Apply(RepeatDto dto, PipeLink link)
    {
        lock (Gate)
        {
            _link = link;
            _active = dto.Active && !_off;
            _skills = new HashSet<int>(dto.Skills ?? new List<int>());
            _interval = Math.Clamp(dto.IntervalMs, 50, 500);
            _early = dto.Early;
            _earlyWindow = Math.Clamp(dto.EarlyMs, 50, 500) / 1000f;
            // the conditional rules belong to "연속 입력": by a buff first (the more particular condition), then by a skill, each in the order of its list
            var rules = new List<Rule>();
            if (_active)
            {
                rules.AddRange(ParseBuffRules(dto.BuffRules));
                rules.AddRange(ParseRules(dto.Rules));
            }

            _rules = rules;
        }

        if ((_active || _combat) && !_patched) Patch();
#if DEV_TOOLS
        if (_active || _combat) PatchPlayLog();
#endif
        if (!_active) Stop();
        foreach (var hold in Held) hold.Repeat = hold.Skill > 0 ? _skills.Contains(hold.Skill) : _skills.Count > 0; // a switch changes what a held key does at once
    }

    /// <summary>
    /// The service told the plugin "전투 개선" is on or off and its skills of a fixed form (called on the game's main thread). They work whether the plugin "연속 입력" is on or not: the hooks are in as soon as one of the
    /// two is on, and each part of the code does what its own plugin asked.
    /// </summary>
    public static void ApplyCombat(TargetDto dto, PipeLink link)
    {
        lock (Gate)
        {
            _link = link;
            _combat = dto.Active && !_off;
            _airSkills = _combat ? new HashSet<int>(dto.AirSkills ?? new List<int>()) : new HashSet<int>();
            _groundSkills = _combat ? new HashSet<int>(dto.GroundSkills ?? new List<int>()) : new HashSet<int>();
            if ((_airSkills.Count > 0 || _groundSkills.Count > 0) && !_airPatched) PatchAir();
            _noCounterFollowUp = _combat && dto.NoCounterFollowUp;
            if (_noCounterFollowUp && !_counterPatched) PatchCounter();
        }

        if ((_active || _combat) && !_patched) Patch();
#if DEV_TOOLS
        if (_active || _combat) PatchPlayLog();
#endif
    }

    static List<Rule> ParseRules(List<string> lines)
    {
        var rules = new List<Rule>();
        foreach (var line in lines ?? new List<string>())
        {
            // "d1,d2:a1,a2": the skills D in their order (a rule by a skill has one), then the skills A
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var rule = new Rule();
            foreach (var part in line.Substring(0, colon).Split(','))
                if (int.TryParse(part, out var d) && d > 0 && !rule.D.Contains(d)) rule.D.Add(d);
            foreach (var part in line.Substring(colon + 1).Split(','))
                if (int.TryParse(part, out var a) && a > 0) rule.A.Add(a);
            if (rule.D.Count > 0 && rule.A.Count > 0) rules.Add(rule);
        }

        return rules;
    }

    /// <summary>
    /// The rules by a buff, each "B:N:d1,d2:a1,a2": the buff B, the stacks N it must have at least, the skills D in the order they are tried, and the skills A. A line without N ("B:d1,d2:a1,a2") needs
    /// the buff only (N = 1).
    /// </summary>
    static List<Rule> ParseBuffRules(List<string> lines)
    {
        var rules = new List<Rule>();
        foreach (var line in lines ?? new List<string>())
        {
            var parts = (line ?? "").Split(':');
            if (parts.Length != 3 && parts.Length != 4) continue;
            if (!int.TryParse(parts[0], out var buff) || buff <= 0) continue;
            var stacks = 1;
            if (parts.Length == 4 && (!int.TryParse(parts[1], out stacks) || stacks < 1)) continue;
            var parsed = ParseRules(new List<string> { parts[parts.Length - 2] + ":" + parts[parts.Length - 1] });
            if (parsed.Count == 0) continue;
            parsed[0].Buff = buff;
            parsed[0].Stacks = stacks;
            rules.Add(parsed[0]);
        }

        return rules;
    }

    /// <summary>
    /// How many stacks of the buff (its table id) the player's own character has at this moment: 0 when it does not have it (or it cannot be read). Read from the game's own buff list of the character
    /// (BuffComp, the list the game keeps from the server's buff messages), so it is current at the very press; the stacks are the Layer of the buff entry (a buff without stacks counts as 1), and
    /// of several entries of the same buff the largest counts.
    /// </summary>
    static int BuffStacks(int buffId)
    {
        var best = 0;
        try
        {
            if (!StarOverlay.Ingame.Ui.GameLua.Ready) return 0;
            var list = StarOverlay.Ingame.Targeting.TargetAssistBridge.Manager()?.PlayerEnt?.BuffComp?.buffList_;
            if (list == null) return 0;
            var count = list.Count;
            for (var i = 0; i < count; i++)
            {
                var item = list[i];
                if (item != null && item.BuffBaseId == buffId) best = Math.Max(best, Math.Max(1, item.Layer));
            }
        }
        catch (Exception)
        {
        }

        return best;
    }

    static void Patch()
    {
        _patched = true;
        try
        {
            var harmony = new Harmony("staroverlay.skillrepeat");
            Hook(harmony, typeof(PlayerInputController), "processAttacksPressed", nameof(BeforeKeyDown), nameof(AfterKeyDown));
            Hook(harmony, typeof(PlayerInputController), "processAttacksReleased", nameof(BeforeKeyUp));
            Hook(harmony, typeof(ZSkillInputMgr), "FirePlaySkillEvent", nameof(BeforeFire), nameof(AfterFire));
            Hook(harmony, typeof(ZSkillInputMgr), "updateSlotPress", nameof(BeforeSlotPress));
            Hook(harmony, typeof(ZSkillInputMgr), "cacheInput", nameof(BeforeRelease));
            Plugin.L.LogInfo("skill repeat: hooks are in");
        }
        catch (Exception e)
        {
            Fail("hooks failed: " + e.Message);
            return;
        }

        try
        {
            // whether a repeat really starts the skill (the game's control plays it), not only takes the press into its input cache; without this hook the repeat works as before
            var useSkill = AccessTools.Method(typeof(CharCtrlCompBase), "UseSkill");
            if (useSkill != null)
            {
                var harmony = new Harmony("staroverlay.skillrepeat.start");
                harmony.Patch(useSkill, prefix: new HarmonyMethod(typeof(HeldSkillRepeater), nameof(NoteSkillStart)));
                _startHooked = true;
                // a UseSkill alone is no start: the skill starts when its first stage is entered (measured: in the same call, a millisecond after UseSkill). A UseSkill without a stage
                // (seen when the switch from the fall was forced) did not play the skill. Without this hook UseSkill counts, as before.
                var stageEnter = AccessTools.Method(typeof(CtrlSkillComp), "onStageEnter");
                if (stageEnter != null)
                {
                    harmony.Patch(stageEnter, prefix: new HarmonyMethod(typeof(HeldSkillRepeater), nameof(NoteStageEnter)));
                    _stageHooked = true;
                }
            }
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning("skill repeat: skill start hook failed: " + e.Message);
        }
    }

    static bool _startHooked;    // the hook that sees a skill really start is in
    static bool _stageHooked;    // ... and the one that sees its first stage entered
    static bool _repeatUsed;     // set while our own repeat is made: the game's control called UseSkill
    static bool _repeatStaged;   // ... and the player's skill entered a stage
    static float _usedAt;        // when our own repeat last called UseSkill without a stage in the same call
    static bool _lateStage;      // a stage of the player's skill was entered shortly after such a UseSkill (outside our call): the skill did start
    static int _repeatSkill;     // the skill the game found for our own repeat (set in its fire)
    static int _airWaitTries;    // repeats in a row the game took into its input cache while the player was in the air, without starting the skill
#if DEV_TOOLS
    static float _airWaitSince;
#endif

    /// <summary>Whether our own repeat really started the skill: its first stage was entered (or, without the stage hook, UseSkill was called).</summary>
    static bool RepeatStarted => _stageHooked ? _repeatStaged : _repeatUsed;

    static void NoteSkillStart()
    {
        if (_repeating) _repeatUsed = true;
    }

    static void NoteStageEnter(CtrlSkillComp __instance)
    {
        try
        {
            if (_repeating)
            {
                _repeatStaged = true;
                return;
            }

            if (_usedAt <= 0f || Time.realtimeSinceStartup - _usedAt > 0.1f) return;
            var player = StarOverlay.Ingame.Targeting.TargetAssistBridge.Manager()?.PlayerEnt;
            if (player != null && __instance?.Host != null && __instance.Host.Pointer == player.Pointer) _lateStage = true;
        }
        catch (Exception)
        {
        }
    }

    /// <summary>A skill of the fixed forms of "전투 개선" (the air list or the ground list).</summary>
    static bool FixedFormSkill(int id) => id > 0 && (_airSkills.Contains(id) || _groundSkills.Contains(id));

    /// <summary>Whether the player's actor state is the fall (PlayerCtrlFall): also the frame of the landing, while the character is grounded but the state has not changed yet.</summary>
    static bool PlayerFalling()
    {
        try
        {
            var current = StarOverlay.Ingame.Targeting.TargetAssistBridge.Manager()?.PlayerEnt?.CtrlComp?.CurrentCtrlBase;
            return current != null && current.TryCast<PlayerCtrlFall>() != null;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Whether the game says the player is in the air now (false when it cannot be read).</summary>
    static bool PlayerInSky(Hold hold)
    {
        try
        {
            var mgr = hold.Mgr ?? StarOverlay.Ingame.Targeting.TargetAssistBridge.Manager()?.PlayerEnt?.SkillInputComp?.SkillInputMgr;
            if (mgr == null) return false;
            _inSkyMethod ??= AccessTools.Method(typeof(ZSkillInputMgr), "playerIsInSky");
            return _inSkyMethod != null && _inSkyMethod.Invoke(mgr, null) is true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    static void Hook(Harmony harmony, Type type, string method, string prefix, string postfix = null)
    {
        var original = AccessTools.Method(type, method) ?? throw new InvalidOperationException(type.Name + "." + method + " not found");
        harmony.Patch(original,
            prefix: new HarmonyMethod(typeof(HeldSkillRepeater), prefix),
            postfix: postfix == null ? null : new HarmonyMethod(typeof(HeldSkillRepeater), postfix));
    }

    // ---- what the game does when a key is pressed: key down -> fire the skill -> mark the slot as pressed; key up -> clear the slot, cache the input

    static bool BeforeKeyDown(PlayerInputController __instance, InputActionEventArgs inputActionEventData)
    {
        _pressController = __instance;
        _pressArgs = inputActionEventData;
        _pressInProgress = true;
        PressHolds.Clear();
        if (!_injecting) LearnAttackAction(__instance, inputActionEventData);
        return true;
    }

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
        if (!ZInputManager.IsCreated) return;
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
#if DEV_TOOLS
        StarOverlay.Ingame.Ui.StickerCache.Diag($"hold: the game's key setting of action {action} ({watch.BindingText}) {(down ? "matches" : "does NOT match")} the {(mouse ? "mouse button" : "key")} that is down: the physical {(mouse ? "mouse buttons" : "keys")} {(down ? "are" : "are not")} used for a key the game did not handle{(char)10}");
#endif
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
                                bound = new Bound { Key = (KeyCode)id, Vk = VirtualKey((KeyCode)id), Modifier = single.Modifier };
                            else if (single.DeviceType == EInputDeviceType.Mouse && id >= 0 && id <= 6)
                                bound = new Bound { Mouse = true, Key = KeyCode.Mouse0 + id, Vk = id switch { 0 => 0x01, 1 => 0x02, 2 => 0x04, 3 => 0x05, 4 => 0x06, _ => 0 }, Modifier = single.Modifier };
#if DEV_TOOLS
                            text += $"{(text.Length > 0 ? " " : "")}{single.DeviceType}:{id}{(single.Modifier != 0 ? "+mod" + single.Modifier : "")}";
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
    static bool PhysicalDown(KeyWatch watch)
    {
        if (watch.Bindings.Length == 0) return false;
        bool? ctrl = null;
        foreach (var bound in watch.Bindings)
        {
            if ((bound.Mouse ? _mouseIdsOk : _keyIdsOk) != 1) continue;
            if (!KeyDown(bound.Key, bound.Vk)) continue;
            ctrl ??= KeyDown(KeyCode.LeftControl, 0xA2) || KeyDown(KeyCode.RightControl, 0xA3);
            var modifierOk = bound.Modifier switch
            {
                0 => ctrl == false,
                1 => ctrl == true,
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
            if (hold.ActionId == action) return true;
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
        if (!_active || _skills.Count == 0 || _injectFailures >= MaxFailures || !focused || !ZInputManager.IsCreated)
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
#if DEV_TOOLS
        if (focusBack) StarOverlay.Ingame.Ui.StickerCache.Diag($"hold: the game has the focus again; {InputState(input, anyKey)}; holds {Held.Count}{(char)10}");
#endif
        var pressed = false;
        foreach (var pair in AttackActions)
        {
            var action = pair.Key;
            var watch = pair.Value;
            ReadBindings(input, action, watch); // the game's current key setting (a change in the settings is seen within a second)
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
            var physicalDown = !gameDown && PhysicalDown(watch);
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
            else if (watch.Blocked) watch.Result = "a skill went out without a hold: not again until the key is let go";
            else if (now - watch.DownSince >= UnhandledDelay && now >= watch.NextTry)
            {
                watch.NextTry = now + UnhandledRetry;
                watch.Result = PressForGame(input, action, watch, gameDown);
                pressed = true; // one a frame
            }

#if DEV_TOOLS
            if (now >= watch.LogAt)
            {
                watch.LogAt = now + 0.5f;
                StarOverlay.Ingame.Ui.StickerCache.Diag($"hold: the key of action {action} is down without a hold (the game's input says down {gameDown}, physical key down {physicalDown}; setting {watch.BindingText}); {InputState(input, anyKey)}: {watch.Result}{(char)10}");
            }
#endif
        }
    }

    static void ResetWatch(KeyWatch watch)
    {
        watch.DownSince = -1f;
        watch.Blocked = false;
        watch.NextTry = 0f;
        watch.LogAt = 0f;
    }

#if DEV_TOOLS
    static string InputState(ZInputManager input, bool anyKey)
    {
        var state = $"focused {Application.isFocused}, any key {anyKey}";
        try
        {
            state += $", the game's input enabled {input.Enabled}";
            var controller = _gameController;
            if (controller != null) state += $", ignores keyboard {controller.IgnoreKeyboard}, window focus {controller.isFocusUI_}";
        }
        catch (Exception e)
        {
            state += ", unreadable: " + e.Message;
        }

        return state;
    }
#endif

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
            if (++_injectFailures >= MaxFailures) Plugin.L.LogWarning("skill repeat: the press of a key the game did not handle failed: " + failed);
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

        if (!made && _injectFired) watch.Blocked = true; // a skill went out but nothing holds: not again until the key is let go
        if (failed != null) return "the press for the game failed: " + failed;
        var result = $"키가 눌려 있는데 게임이 누름을 처리하지 않아 대신 처리함 (칸 {slot}): hold {(made ? "made" : "not made")}, a skill was fired {_injectFired}{(watch.Blocked ? ", not tried again until the key is let go" : "")}";
#if DEV_TOOLS
        StarOverlay.Ingame.Ui.StickerCache.Diag($"hold: {result} (action {action}, the game's input says down {gameDown}){(char)10}");
#endif
        return result;
    }

    /// <summary>The skill id a slot shows now (a derived form while there is one): 0 when the slot holds no skill, -1 when it cannot be read.</summary>
    static int SlotSkillId(int slot)
    {
        try
        {
            if (!StarOverlay.Ingame.Ui.GameLua.Ready) return -1;
            var comp = StarOverlay.Ingame.Targeting.TargetAssistBridge.Manager()?.PlayerEnt?.SkillInputComp;
            if (comp == null) return -1;
            return comp.dataMgr_.TryGetSkillDataBySlotId(slot, out var data) && data != null ? RowId(data) : 0;
        }
        catch (Exception)
        {
            return -1;
        }
    }

    /// <summary>
    /// True when the key of the hold would press a slot that holds no skill now (a derived skill that has gone and left nothing): there is nothing to press, so nothing is called and
    /// nothing is tried again at every frame; the repeat goes on by itself when a skill shows in the slot again. A slot that cannot be read counts as not empty.
    /// </summary>
    static bool SlotIsEmpty(Hold hold) => hold.Slot > 0 && SlotSkillId(hold.Slot) == 0;

    /// <summary>
    /// The skill data of a condition skill, found by its skill number: the data of the slot that shows that skill now (it shows in one of the slots 1 to 12 while it can be used), and whether the
    /// game would take it now (the game's own check: cooldown, resources, another skill running). No key and no slot number is looked at.
    /// </summary>
    static bool SafeSky(SkillControlData data)
    {
        try
        {
            return data != null && data.CanPlayInSky;
        }
        catch (Exception)
        {
            return false;
        }
    }

    static bool ConditionReady(int id, out SkillControlData data, out ZSkillInputMgr mgr)
    {
        data = null;
        mgr = null;
        try
        {
            if (!StarOverlay.Ingame.Ui.GameLua.Ready) return false;
            var comp = StarOverlay.Ingame.Targeting.TargetAssistBridge.Manager()?.PlayerEnt?.SkillInputComp;
            if (comp == null) return false;
            mgr = comp.SkillInputMgr;
            for (var slot = 1; slot <= 12 && data == null; slot++)
                if (comp.dataMgr_.TryGetSkillDataBySlotId(slot, out var shown) && shown != null && RowId(shown) == id) data = shown;
            if (data == null || mgr == null) return false;
            bool usable;
            try
            {
                usable = mgr.checkSkillCanUsed(data);
            }
            catch (Exception)
            {
                usable = true;
            }

#if DEV_TOOLS
            var inSky = false;
            var inCd = false;
            try
            {
                inSky = data.CanPlayInSky;
                inCd = data.IsInSkillCd;
            }
            catch (Exception)
            {
            }

            var state = $"rule: condition skill {id} shows, the game takes it {usable} (the table lets it be played in the sky: {inSky}; cooling down: {inCd}){(char)10}";
            if (state != _lastReadyLog)
            {
                _lastReadyLog = state;
                StarOverlay.Ingame.Ui.StickerCache.Diag(state);
            }
#endif
            return usable;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>While a skill of the air list is fired, it may be played in the air (the check that stops a skill played too low).</summary>
    static void AfterCheckSky(ref bool __result)
    {
        if (!_spoofInFire) return;
        if (_checkAsked++ == 0) _checkWas = __result;
        __result = true;
    }

    /// <summary>"공중 반격 후속 끄기": the stage step "set the next stage" (StageBehaveFuncHelper.behaveSetNextStageIdx); put in when the option is switched on the first time (nothing hooks it before), afterwards it returns at once while the option or "전투 개선" is off.</summary>
    static void PatchCounter()
    {
        if (_counterPatched) return;
        _counterPatched = true;
        try
        {
            var helper = AccessTools.TypeByName("StageBehaveFuncHelper");
            var step = helper == null ? null : AccessTools.Method(helper, "behaveSetNextStageIdx");
            if (step == null)
            {
                Plugin.L.LogWarning("skill repeat: the next-stage step of 공중 반격 was not found");
                return;
            }

            new Harmony("staroverlay.combat.counter").Patch(step, postfix: new HarmonyMethod(typeof(HeldSkillRepeater), nameof(AfterCounterNextStage)));
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning("skill repeat: counter hook failed: " + e.Message);
        }
    }

    /// <summary>
    /// The stage step of 공중 반격 (141901) that picks its follow-up: while 용기 or another resource is enough (the game's own conditions, left as they are) it sets the next stage to 3 (the jump back), else to -1 and the skill ends.
    /// With "공중 반격 후속 끄기" on, a next stage 3 of the player's own 141901 block becomes -1 right after the game set it, so the skill ends at that moment (its StopStage step follows as before); the table itself, any other
    /// skill, entity or value stays the game's own.
    /// </summary>
    static void AfterCounterNextStage(ZEntity __0, LogicRuntimeBlock __2)
    {
        if (!_noCounterFollowUp) return;
        try
        {
            var data = __2?.BlockData;
            if (data == null || data.NextStageIdx != CounterFollowUpStage || data.LogicDataId != CounterStages) return;
            var player = StarOverlay.Ingame.Targeting.TargetAssistBridge.Manager()?.PlayerEnt;
            if (__0 == null || player == null || __0.Pointer != player.Pointer) return;
            data.NextStageIdx = -1;
#if DEV_TOOLS
            PlayLog($"play: 후속 끄기: next stage 3 -> -1; {PlayState()}");
#endif
        }
        catch (Exception)
        {
        }
    }

    /// <summary>The patch of that check; put in when the setting is switched on the first time, so that nothing hooks it while it is off.</summary>
    static void PatchAir()
    {
        if (_airPatched) return;
        _airPatched = true;
        try
        {
            var harmony = new Harmony("staroverlay.skillrepeat.air");
            foreach (var type in new[] { typeof(PlayerCtrlSkill), typeof(PlayerCtrlComp) })
            {
                var check = AccessTools.Method(type, "CheckSkySkill");
                if (check != null) harmony.Patch(check, postfix: new HarmonyMethod(typeof(HeldSkillRepeater), nameof(AfterCheckSky)));
            }
            try
            {
                var useSkill = AccessTools.Method(typeof(CharCtrlCompBase), "UseSkill");
                if (useSkill != null) harmony.Patch(useSkill, prefix: new HarmonyMethod(typeof(HeldSkillRepeater), nameof(BeforeCtrlUseSkill)));
                var helper = AccessTools.TypeByName("StageConditionHelper");
                var onGround = helper == null ? null : AccessTools.Method(helper, "conditionIsInGround");
                if (onGround != null) harmony.Patch(onGround, postfix: new HarmonyMethod(typeof(HeldSkillRepeater), nameof(AfterStageOnGround)));
            }
            catch (Exception e)
            {
                Plugin.L.LogWarning("skill repeat: stage condition hook failed: " + e.Message);
            }

#if DEV_TOOLS
            PatchPlayLog();
#endif
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning("skill repeat: air hooks failed: " + e.Message);
        }
    }

#if DEV_TOOLS
    static bool _playLogPatched;

    /// <summary>Development build: the read-only hooks of the play log (skill use, stages, the stage conditions, hits). Put in with the air hooks, or as soon as "연속 입력" or "전투 개선" is on, so that 찰나 (1424) is logged without an air list.</summary>
    static void PatchPlayLog()
    {
        if (_playLogPatched) return;
        _playLogPatched = true;
        try
        {
            var harmony = new Harmony("staroverlay.skillrepeat.playlog");
            var installed = "";
            foreach (var (type, name, handler) in new[]
            {
                (typeof(PlayerSkillInputComp), "OnUseSkillSuccess", nameof(LogUseSuccess)),
                (typeof(CharCtrlCompBase), "UseSkill", nameof(LogCtrlUseSkill)),
                (typeof(ZSkillShow), "PlaySkillStage", nameof(LogShowStage)),
                (typeof(ZEntityHelper), "PlaySkillStage", nameof(LogPlayStage)),
                (typeof(ZEntityHelper), "SkillPlayBeHit", nameof(LogSkillHit)),
                (typeof(ZEntityHelper), "BulletPlayBeHit", nameof(LogBulletHit)),
                (typeof(ZEntityHelper), "PlayBullet", nameof(LogPlayBullet)),
            })
            {
                try
                {
                    var method = AccessTools.Method(type, name);
                    if (method == null)
                    {
                        installed += $" {type.Name}.{name}=missing";
                        continue;
                    }

                    harmony.Patch(method, prefix: new HarmonyMethod(typeof(HeldSkillRepeater), handler));
                    installed += $" {type.Name}.{name}=in";
                }
                catch (Exception e)
                {
                    installed += $" {type.Name}.{name}=failed({e.Message})";
                }
            }

            foreach (var (name, handler) in new[] { ("conditionIsInAir", nameof(LogStageInAir)), ("conditionIsInGround", nameof(LogStageInGround)) })
            {
                try
                {
                    var helper = AccessTools.TypeByName("StageConditionHelper");
                    var condition = helper == null ? null : AccessTools.Method(helper, name);
                    if (condition == null)
                    {
                        installed += $" {name}=missing";
                        continue;
                    }

                    harmony.Patch(condition, postfix: new HarmonyMethod(typeof(HeldSkillRepeater), handler));
                    installed += $" {name}=in";
                }
                catch (Exception e)
                {
                    installed += $" {name}=failed({e.Message})";
                }
            }

            // 찰나 진단: the stage steps (enter/exit, the conditions and steps of the stage triggers, the stage messages to the server, a forced change from the server)
            foreach (var (typeName, name, handler, after) in new[]
            {
                ("Panda.ZGame.CtrlSkillComp", "onStageEnter", nameof(LogStageEnter), false),
                ("Panda.ZGame.CtrlSkillComp", "OnStageExit", nameof(LogStageExit), false),
                ("Panda.ZGame.CtrlSkillComp", "onSkillStop", nameof(LogSkillStop), false),
                ("Panda.ZGame.CtrlSkillComp", "SwitchToNextStage", nameof(LogSwitchStage), false),
                ("Panda.ZGame.CtrlSkillComp", "onSyncSkillStageTrigger", nameof(LogSyncTrigger), false),
                ("Panda.ZGame.CtrlSkillComp", "syncSkillStageEnd", nameof(LogSyncStageEnd), false),
                ("Panda.ZGame.CtrlSkillComp", "forceSyncBtnState", nameof(LogBtnState), false),
                ("Panda.ZGame.LogicRuntimeBlock", "ForceSwitchStage", nameof(LogForceSwitch), false),
                ("Panda.ZGame.LogicRuntimeBlock", "Run", nameof(LogBlockRun), false),
                ("Panda.ZGame.PlayerCtrlSkill", "ForceChangeSkill", nameof(LogForceChange), false),
                ("Panda.ZGame.PlayerCtrlComp", "ForceChangeSkill", nameof(LogForceChange), false),
                ("Panda.ZGame.BattleLogicHelper", "GetConditionRes", nameof(LogCondition), true),
                ("Panda.ZGame.BattleLogicHelper", "DoBehave", nameof(LogBehave), false),
                ("Panda.ZGame.BattleLogicHelper", "GetTiming", nameof(LogTiming), false),
                ("Panda.ZGame.BattleLogicHelper", "FireEventTrigger", nameof(LogFireTrigger), false),
                ("StageBehaveFuncHelper", "behaveSetNextStageIdx", nameof(LogSetNextStage), true),
                ("StageBehaveFuncHelper", "behaveStageEnd", nameof(LogBehaveStageEnd), true),
                ("StageBehaveFuncHelper", "behaveEnterFixedStage", nameof(LogFixedStage), true),
                // the gates between a press the game took (FirePlaySkillEvent) and the real start (UseSkill): logged only around a fire of 공중 반격 / 찰나
                ("Panda.ZGame.PlayerCtrlComp", "onInputSkill", nameof(LogGateInput), false),
                ("Panda.ZGame.PlayerCtrlComp", "onInputSkillForceUsed", nameof(LogGateInputForced), false),
                ("Panda.ZGame.PlayerCtrlComp", "CheckSkySkill", nameof(LogGateSkyComp), true),
                ("Panda.ZGame.PlayerCtrlSkill", "CheckSkySkill", nameof(LogGateSkySkill), true),
                ("Panda.ZGame.CharCtrlCompBase", "CanSwitchToSkillState", nameof(LogGateCanSwitch), true),
                ("Panda.ZGame.PlayerCtrlSkill", "CanSwitchToNewSkill", nameof(LogGateNewSkill), true),
                ("Panda.ZGame.CtrlCompBase", "CanEnterState", nameof(LogGateCanEnter), true),
                ("Panda.ZGame.CtrlCompBase", "TrySwitchState", nameof(LogGateTrySwitch), false),
                ("Panda.ZGame.PlayerCtrlComp", "OnStateChanged", nameof(LogGateStateChanged), false),
                ("Panda.ZGame.ZSkillInputMgr", "checkCantInput", nameof(LogGateCantInput), true),
                ("Panda.ZGame.ZSkillInputMgr", "checkSkillCanUsed", nameof(LogGateCanUsed), true),
            })
            {
                try
                {
                    var type = AccessTools.TypeByName(typeName);
                    var method = type == null ? null : AccessTools.Method(type, name);
                    if (method == null)
                    {
                        installed += $" {typeName}.{name}=missing";
                        continue;
                    }

                    var patch = new HarmonyMethod(typeof(HeldSkillRepeater), handler);
                    if (after) harmony.Patch(method, postfix: patch);
                    else harmony.Patch(method, prefix: patch);
                    installed += $" {type.Name}.{name}=in";
                }
                catch (Exception e)
                {
                    installed += $" {typeName}.{name}=failed({e.Message})";
                }
            }

            PlayLog($"play: hooks:{installed}");
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning("skill repeat: play log hooks failed: " + e.Message);
        }
    }
#endif

#if DEV_TOOLS
    /// <summary>What the game says about the skill data and the player at this moment (to see what decides the sky form): the data's own sky flag, the player in the air, the sky combo id.</summary>
    static string FireState(ZSkillInputMgr mgr, SkillControlData data)
    {
        try
        {
            _inSkyMethod ??= AccessTools.Method(typeof(ZSkillInputMgr), "playerIsInSky");
            var inSky = _inSkyMethod != null && (bool)_inSkyMethod.Invoke(mgr, null);
            var combo = AccessTools.Method(typeof(ZSkillInputMgr), "get_skyComboSkillId_")?.Invoke(mgr, null);
            var row = typeof(SkillControlData).GetProperty("SkillRow")?.GetValue(data);
            var minHeight = row?.GetType().GetProperty("PlayInSkyHeight")?.GetValue(row);
            return $"data sky flag {data.CanPlayInSky}, game says in the air {inSky}, sky combo id {combo}, table height for the sky form {minHeight}";
        }
        catch (Exception e)
        {
            return "unreadable: " + e.Message;
        }
    }
#endif

#if DEV_TOOLS
    /// <summary>Development log of what the game does after a skill was sent (read only): the game tells the skill use succeeded, and the skill stage of the player starts.</summary>
    static string PlayState()
    {
        try
        {
            var mgr = StarOverlay.Ingame.Targeting.TargetAssistBridge.Manager()?.PlayerEnt?.SkillInputComp?.SkillInputMgr;
            _inSkyMethod ??= AccessTools.Method(typeof(ZSkillInputMgr), "playerIsInSky");
            var inSky = mgr != null && _inSkyMethod != null && (bool)_inSkyMethod.Invoke(mgr, null);
            return $"t {Time.realtimeSinceStartup:0.000}, game says in the air {inSky}";
        }
        catch (Exception)
        {
            return $"t {Time.realtimeSinceStartup:0.000}";
        }
    }

    static int _conditionLogs;

    /// <summary>The stage conditions "is the entity in the air / on the ground" (the steps that may pick the sky or the ground stages of a skill): what they answered, read only. The player's own only.</summary>
    static void LogStageCondition(string name, ZEntity entity, bool result)
    {
        if (!InPlayWindow() || _conditionLogs > 60) return;
        try
        {
            if (!IsPlayer(entity)) return;
            _conditionLogs++;
            PlayLog($"play: stage condition {name} answered {result} for the player; {PlayState()}");
        }
        catch (Exception)
        {
        }
    }

    static void LogStageInAir(ZEntity __0, bool __result) => LogStageCondition("in the air", __0, __result);

    static void LogStageInGround(ZEntity __0, bool __result) => LogStageCondition("on the ground", __0, __result);

    static bool InPlayWindow() => Time.realtimeSinceStartup <= _playWindowUntil;

    static void LogUseSuccess(int __0)
    {
        if (InPlayWindow()) PlayLog($"play: the game says the skill use succeeded: {__0}; {PlayState()}");
    }

    // the skills whose plays are always logged, and their stage groups: 찰나 (which stage makes a tornado), 공중 반격 (why its follow-up does not come out at low 용기)
    static readonly HashSet<int> WatchSkills = new() { 1424, 1419 };
    static readonly HashSet<int> WatchStages = new() { 142401, 141901 };
    const int FightResCondition = 106;   // Zproto.EConditionType.Condition_FightRes
    static readonly string[] CompareNames = { "ENone", "EEqual", "EUnequal", "EGreater", "EGreaterAndEqual", "ELess", "ELessAndEqual" }; // Zproto.ECompareType

    static string CompareName(object compare)
    {
        try
        {
            var n = Convert.ToInt32(compare);
            return n >= 0 && n < CompareNames.Length ? CompareNames[n] : n.ToString();
        }
        catch (Exception)
        {
            return Value(compare, 0);
        }
    }

    static int IntOf(object value)
    {
        try
        {
            return value == null ? 0 : Convert.ToInt32(value);
        }
        catch (Exception)
        {
            return 0;
        }
    }

    static object FirstItem(object list)
    {
        try
        {
            var count = list?.GetType().GetProperty("Count") ?? list?.GetType().GetProperty("Length");
            var item = list?.GetType().GetProperty("Item", new[] { typeof(int) });
            return count != null && item != null && IntOf(count.GetValue(list)) > 0 ? item.GetValue(list, new object[] { 0 }) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The player's fight resource now (ZBattleUtils.GetFightResource), and what the player's BattleResComp says for the same key when it can be found: "now X (res comp Y)".</summary>
    static string FightResource(int id)
    {
        var text = "";
        try
        {
            var player = StarOverlay.Ingame.Targeting.TargetAssistBridge.Manager()?.PlayerEnt;
            if (player == null) return "no player";
            text = "now " + ZBattleUtils.GetFightResource(player, id);
            foreach (var prop in player.GetType().GetProperties())
            {
                if (prop.PropertyType.Name != "BattleResComp" || prop.GetIndexParameters().Length != 0) continue;
                var comp = prop.GetValue(player);
                var byKey = comp?.GetType().GetMethod("GetBattleResByKey");
                if (byKey != null) text += $" (BattleResComp.{prop.Name} {byKey.Invoke(comp, new object[] { id })})";
                break;
            }
        }
        catch (Exception e)
        {
            text += " (unreadable: " + e.Message + ")";
        }

        return text;
    }

    /// <summary>The index of the block's stage (LogicStage.StageIdx).</summary>
    static string StageIdx(object block) => Value(Prop(Prop(block, "stage_"), "StageIdx"), 0);
    static int _hitLogs;

    /// <summary>찰나 starts or plays a stage: the play log is open for 1.5 s from now (also without an air list).</summary>
    static void OpenFlashWindow()
    {
        var until = Time.realtimeSinceStartup + 1.5f;
        if (!InPlayWindow()) _stageTablesShown.Clear();
        // the line limits count from each use or stage, not from the window: skills chained without a pause keep one window open, and a limit per window cut the log off
        _hitLogs = 0;
        _tornadoLogs = 0;

        if (until > _playWindowUntil) _playWindowUntil = until;
    }

    /// <summary>One line of the play log: into sticker-diag.txt and into %LOCALAPPDATA%\StarOverlay\tornado-diag.txt (the file the service writes the hits of 찰나 and the tornadoes to, so both are in one file by the clock).</summary>
    static void PlayLog(string text)
    {
        StarOverlay.Ingame.Ui.StickerCache.Diag(text + (char)10);
        TornadoLine(text);
    }

    static int _tornadoLogs;
    static string _tornadoLast = "";
    static int _tornadoRepeats;
    static string _tornadoPath;

    /// <summary>
    /// A line of tornado-diag.txt ("HH:mm:ss.fff [game] text"), at most 800 per window of 찰나. The same line again (a condition asked at every frame) is counted and written once as "(the line above N more times)".
    /// The service appends to the same file, so it is opened shared and a busy file is tried again.
    /// </summary>
    static void TornadoLine(string text)
    {
        if (text == _tornadoLast)
        {
            _tornadoRepeats++;
            return;
        }

        if (_tornadoRepeats > 0) AppendTornado($"(the line above {_tornadoRepeats} more times)");
        _tornadoRepeats = 0;
        _tornadoLast = text;
        AppendTornado(text);
    }

    static void AppendTornado(string text)
    {
        if (_tornadoLogs >= 800) return;
        _tornadoLogs++;
        var bytes = System.Text.Encoding.UTF8.GetBytes($"{DateTime.Now:HH:mm:ss.fff} [game] {text}{Environment.NewLine}");
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (_tornadoPath == null)
                {
                    var folder = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StarOverlay");
                    System.IO.Directory.CreateDirectory(folder);
                    _tornadoPath = System.IO.Path.Combine(folder, "tornado-diag.txt");
                }

                using var file = new System.IO.FileStream(_tornadoPath, System.IO.FileMode.Append, System.IO.FileAccess.Write, System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete);
                file.Write(bytes, 0, bytes.Length);
                return;
            }
            catch (System.IO.IOException)
            {
            }
            catch (Exception)
            {
                return;
            }
        }
    }

    // ---- 찰나 진단: the stage steps of the player's skill (which stage comes next and why) ----

    static readonly HashSet<string> _stageTablesShown = new();
    static float _stageEnteredAt;
    static readonly Dictionary<Type, System.Reflection.PropertyInfo[]> _props = new();
    static readonly HashSet<string> _skipProps = new() { "Pointer", "ObjectClass", "WasCollected", "isWrapped", "pooledPtr" };

    static bool IsPlayer(ZEntity entity)
    {
        try
        {
            var player = StarOverlay.Ingame.Targeting.TargetAssistBridge.Manager()?.PlayerEnt;
            return entity != null && player != null && entity.Pointer == player.Pointer;
        }
        catch (Exception)
        {
            return false;
        }
    }

    static object Prop(object o, string name)
    {
        try
        {
            return o?.GetType().GetProperty(name)?.GetValue(o);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The readable properties of a game object as "name=value" (numbers, flags, enums, strings, lists of up to 12, objects of the game down to <paramref name="depth"/> levels); delegates are left out.</summary>
    static string Describe(object o, int depth)
    {
        if (o == null) return "null";
        try
        {
            var type = o.GetType();
            if (!_props.TryGetValue(type, out var props))
            {
                props = Array.FindAll(type.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly),
                    p => p.CanRead && p.GetIndexParameters().Length == 0 && !_skipProps.Contains(p.Name) && !typeof(Delegate).IsAssignableFrom(p.PropertyType) && !IsDelegateLike(p.PropertyType));
                _props[type] = props;
            }

            var parts = new List<string>();
            foreach (var prop in props)
            {
                string value;
                try
                {
                    value = Value(prop.GetValue(o), depth);
                }
                catch (Exception)
                {
                    value = "?";
                }

                parts.Add(prop.Name + "=" + value);
            }

            return string.Join(" ", parts);
        }
        catch (Exception e)
        {
            return "unreadable: " + e.Message;
        }
    }

    static bool IsDelegateLike(Type type)
    {
        var name = type.FullName ?? type.Name;
        return name.Contains("Action") || name.Contains("Func`") || name.Contains("Delegate") || name.Contains("EventHandler") || name.Contains("ZEvent");
    }

    static string Value(object v, int depth)
    {
        if (v == null) return "null";
        if (v is string s) return s;
        var type = v.GetType();
        if (type.IsPrimitive || type.IsEnum) return v.ToString();
        if (type.FullName == "Il2CppSystem.String") return v.ToString();
        if (depth <= 0) return type.Name;
        var count = type.GetProperty("Count") ?? type.GetProperty("Length");
        var item = type.GetProperty("Item", new[] { typeof(int) });
        if (count != null && item != null)
        {
            var n = Convert.ToInt32(count.GetValue(v));
            var items = new List<string>();
            for (var i = 0; i < n && i < 12; i++) items.Add(Value(item.GetValue(v, new object[] { i }), depth - 1));
            return "[" + string.Join(", ", items) + (n > 12 ? $", … {n}" : "") + "]";
        }

        if ((type.Namespace ?? "").StartsWith("Panda") || type.Namespace == null || type.Namespace.Length == 0) return "{" + Describe(v, depth - 1) + "}";
        return type.Name;
    }

    /// <summary>A short line about a logic block: its stage now, the data of the block (next stage, the trigger and condition group that passed last, uuid, logic data id, run counts).</summary>
    static string BlockText(object block) =>
        block == null ? "block null" : $"block stage {StageIdx(block)} end {Value(Prop(block, "LogicIsEnd"), 0)} listenServer {Value(Prop(block, "IsListenServer"), 0)} data {{{Describe(Prop(block, "BlockData"), 1)}}}";

    /// <summary>The stage table of the block's stage (its triggers, their conditions and steps), once per stage in a window of 찰나: what the game reads to pick the next stage.</summary>
    static void ShowStageTable(object block)
    {
        try
        {
            var data = Prop(block, "BlockData");
            var key = $"{Value(Prop(data, "LogicDataId"), 0)}/{StageIdx(block)}";
            if (!_stageTablesShown.Add(key)) return;
            var stage = Prop(block, "StageData");
            var info = Prop(stage, "CurStageInfo");
            var logic = Prop(Prop(info, "LogicData"), "StageLogicInfo");
            PlayLog($"stage table {key}: stage {Value(Prop(logic, "StageId"), 0)} type {Value(Prop(logic, "StageType"), 0)} duration {Value(Prop(stage, "Duration"), 0)} events {{{Describe(Prop(info, "EventData"), 2)}}}");
            var triggers = Prop(logic, "StageTriggerList");
            var count = IntOf(triggers?.GetType().GetProperty("Count")?.GetValue(triggers));
            var item = triggers?.GetType().GetProperty("Item", new[] { typeof(int) });
            for (var i = 0; i < count && item != null; i++)
                PlayLog($"stage table {key} trigger: {Describe(item.GetValue(triggers, new object[] { i }), 6)}");
        }
        catch (Exception)
        {
        }
    }

    static bool IsFlashBlock(object block) => WatchStages.Contains(IntOf(Prop(Prop(block, "BlockData"), "LogicDataId")));

    static object _playerSkillComp;    // the player's CtrlSkillComp (seen by a hook of its own): its logic block is the player's
    static long _playerStageUuid;      // the uuid of the stage the player started last (ZEntityHelper.PlaySkillStage): the skill show of that uuid is the player's

    /// <summary>A component of the game (ZComponent / StateCtrlBase: CtrlSkillComp, CharCtrlCompBase, PlayerCtrlComp, PlayerCtrlSkill) whose owner (Host) is the player; the player's CtrlSkillComp is kept.</summary>
    static bool OwnedByPlayer(object component)
    {
        if (!IsPlayer(Prop(component, "Host") as ZEntity)) return false;
        if (component is CtrlSkillComp) _playerSkillComp = component;
        return true;
    }

    /// <summary>A logic block has no owner: it is the player's when it is the block of the player's CtrlSkillComp (logicRuntimeBlock_).</summary>
    static bool IsPlayerBlock(object block)
    {
        try
        {
            return block is Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase mine && Prop(_playerSkillComp, "logicRuntimeBlock_") is Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase theirs && mine.Pointer == theirs.Pointer;
        }
        catch (Exception)
        {
            return false;
        }
    }

    static void LogStageEnter(object __instance, object __0)
    {
        if (!OwnedByPlayer(__instance)) return;
        if (IsFlashBlock(__0)) OpenFlashWindow();
        if (!InPlayWindow()) return;
        _stageEnteredAt = Time.realtimeSinceStartup;
        PlayLog($"stage: enter, {BlockText(__0)}; {PlayState()}");
        ShowStageTable(__0);
    }

    static void LogStageExit(object __instance, object __0)
    {
        if (!InPlayWindow() || !OwnedByPlayer(__instance)) return;
        PlayLog($"stage: exit after {(Time.realtimeSinceStartup - _stageEnteredAt) * 1000f:0} ms, {BlockText(__0)}; {PlayState()}");
    }

    static void LogSkillStop(object __instance, object __0)
    {
        if (InPlayWindow() && OwnedByPlayer(__instance)) PlayLog($"stage: the skill stops, {BlockText(__0)}; {PlayState()}");
    }

    static void LogSwitchStage(object __instance, int __0)
    {
        if (InPlayWindow() && OwnedByPlayer(__instance)) PlayLog($"stage: CtrlSkillComp.SwitchToNextStage({__0}); {PlayState()}");
    }

    static void LogSyncTrigger(object __instance, int __0, int __1)
    {
        if (InPlayWindow() && OwnedByPlayer(__instance)) PlayLog($"stage: CtrlSkillComp.onSyncSkillStageTrigger exitType {__0} uuid {__1}; {PlayState()}");
    }

    static void LogSyncStageEnd(object __instance, int __0)
    {
        if (InPlayWindow() && OwnedByPlayer(__instance)) PlayLog($"stage: CtrlSkillComp.syncSkillStageEnd uuid {__0} (the client tells the stage end); {PlayState()}");
    }

    static void LogBtnState(object __instance, int __0, bool __1, bool __2)
    {
        if (InPlayWindow() && OwnedByPlayer(__instance)) PlayLog($"stage: CtrlSkillComp.forceSyncBtnState uuid {__0} press {__1} fire trigger {__2}; {PlayState()}");
    }

    static void LogForceSwitch(object __instance, int __0)
    {
        if (InPlayWindow() && IsPlayerBlock(__instance)) PlayLog($"stage: LogicRuntimeBlock.ForceSwitchStage({__0}), {BlockText(__instance)}; {PlayState()}");
    }

    static void LogBlockRun(object __instance, int __0)
    {
        if (InPlayWindow() && IsPlayerBlock(__instance)) PlayLog($"stage: LogicRuntimeBlock.Run(start stage {__0}), {BlockText(__instance)}; {PlayState()}");
    }

    static void LogForceChange(object __instance, object __0)
    {
        if (InPlayWindow() && OwnedByPlayer(__instance)) PlayLog($"stage: ForceChangeSkill (from the server) {Describe(__0, 0)}; {PlayState()}");
    }

    static void LogCondition(ZEntity __0, object __1, object __2, bool __result)
    {
        if (!InPlayWindow() || !IsPlayer(__0)) return;
        var type = IntOf(Prop(__1, "ConditionType"));
        var compare = CompareName(Prop(__1, "CompareType"));
        var extra = "";
        if (type == FightResCondition)
        {
            var id = IntOf(FirstItem(Prop(__1, "ConditionParams")));
            extra = $" | FightRes: resource {id} {FightResource(id)} {compare} threshold (condition Value) {Value(Prop(__1, "Value"), 0)}";
        }

        PlayLog($"condition: {Describe(__1, 2)} compare {compare} => {__result}{extra}; block {Value(Prop(Prop(__2, "BlockData"), "LogicDataId"), 0)} stage {StageIdx(__2)} trigger passed before {Value(Prop(Prop(__2, "BlockData"), "BeforePassTriggerIdx"), 0)}");
    }

    static void LogBehave(ZEntity __0, object __1, object __2)
    {
        if (!InPlayWindow() || !IsPlayer(__0)) return;
        PlayLog($"behave: {Describe(__1, 2)}; {BlockText(__2)}");
    }

    static void LogTiming(ZEntity __0, object __1, object __2)
    {
        if (!InPlayWindow() || !IsPlayer(__0)) return;
        PlayLog($"timing: {Describe(__1, 2)}; block {Value(Prop(Prop(__2, "BlockData"), "LogicDataId"), 0)} stage {StageIdx(__2)}");
    }

    static void LogFireTrigger(int __0, int __1, ZEntity __2)
    {
        if (!InPlayWindow() || !IsPlayer(__2)) return;
        PlayLog($"trigger fired: stage trigger type {__0} param {__1}");
    }

    static void LogSetNextStage(ZEntity __0, object __1, object __2)
    {
        if (InPlayWindow() && IsPlayer(__0)) PlayLog($"behave done: set next stage, params {Value(__1, 1)}, {BlockText(__2)}");
    }

    static void LogBehaveStageEnd(ZEntity __0, object __1, object __2)
    {
        if (InPlayWindow() && IsPlayer(__0)) PlayLog($"behave done: stage end, params {Value(__1, 1)}, {BlockText(__2)}");
    }

    static void LogFixedStage(ZEntity __0, object __1, object __2)
    {
        if (InPlayWindow() && IsPlayer(__0)) PlayLog($"behave done: enter fixed stage, params {Value(__1, 1)}, {BlockText(__2)}");
    }

    static void LogCtrlUseSkill(object __instance, int __0, SkillControlData __1, bool __2, bool __3, bool __4, bool __5, bool __6)
    {
        if (!OwnedByPlayer(__instance)) return;
        var data = __1 == null ? 0 : RowId(__1);
        if (WatchSkills.Contains(__0) || WatchSkills.Contains(data)) OpenFlashWindow();
        if (InPlayWindow()) PlayLog($"play: the player's control plays skill {__0} (data {data}); fight resource 14011 {FightResource(14011)}; {PlayState()}");
        if (GateOpen()) GateLog($"started (UseSkill {__0}, data {data}); {PlayerState(__instance)}");
        _gateUntil = 0f;
        _gateLogs = 0; // every start begins a new count of lines
    }

    // ---- the gates of a fire of 공중 반격 / 찰나: what the game checks between taking the press and starting the skill (development build, read only) ----

    static float _gateUntil;   // the gate log is open until then (a fraction of a second after each fire of a watched skill)
    static float _gateLastAt;  // the last fire that opened it: a pause of a second starts a new count of lines
    static int _gateLogs;
    static int _gateSkill;     // the skill of the fire that opened it
    static object _playerCtrl; // the player's PlayerCtrlComp (seen by onInputSkill / OnStateChanged)

    /// <summary>A fire of a watched skill (공중 반격 1419, 찰나 1424) is made: the gate log is open for 0.15 s, with one line of the player's state.</summary>
    static void OpenGate(SkillControlData data, bool ours)
    {
        var id = data == null ? 0 : RowId(data);
        if (!WatchSkills.Contains(id)) return;
        var now = Time.realtimeSinceStartup;
        if (ours && now - _gateLastAt < 0.05f) return; // a repeat tried at every frame: about every third frame is logged
        if (now - _gateLastAt > 1f) _gateLogs = 0;
        _gateLastAt = now;
        _gateUntil = now + 0.15f;
        _gateSkill = id;
        GateLog($"fire of {id} ({(ours ? "repeat" : "key press")}); {SkillState(data)}; {PlayerState(_playerCtrl)}");
    }

    static bool GateOpen() => _gateUntil > 0f && Time.realtimeSinceStartup <= _gateUntil;

    static void GateLog(string text)
    {
        if (_gateLogs >= 200) return;
        _gateLogs++;
        PlayLog("gate: " + text);
    }

    static string Il2CppName(object o)
    {
        try
        {
            return o is Il2CppSystem.Object obj ? obj.GetIl2CppType().Name : o?.GetType().Name ?? "null";
        }
        catch (Exception)
        {
            return "?";
        }
    }

    /// <summary>The table values of the skill that decide a sky start: may it be played in the sky, the least height for its sky form, cooling down, the game's own "can it be used".</summary>
    static string SkillState(SkillControlData data)
    {
        try
        {
            var row = Prop(data, "SkillRow");
            var mgr = StarOverlay.Ingame.Targeting.TargetAssistBridge.Manager()?.PlayerEnt?.SkillInputComp?.SkillInputMgr;
            bool? usable = null;
            if (mgr != null)
            {
                var opened = _gateUntil;
                _gateUntil = 0f; // our own question is not logged as a gate
                try
                {
                    usable = mgr.checkSkillCanUsed(data);
                }
                finally
                {
                    _gateUntil = opened;
                }
            }

            return $"table: sky play {data.CanPlayInSky}, sky height {Value(Prop(row, "PlayInSkyHeight"), 0)}, cooling down {data.IsInSkillCd}, checkSkillCanUsed {usable?.ToString() ?? "-"}";
        }
        catch (Exception e)
        {
            return "table unreadable: " + e.Message;
        }
    }

    /// <summary>The player's state: in the air (the game's skill input), grounded (the character controller), the height (y), the actor state and its controller.</summary>
    static string PlayerState(object ctrl)
    {
        var text = "";
        try
        {
            var mgr = StarOverlay.Ingame.Targeting.TargetAssistBridge.Manager()?.PlayerEnt?.SkillInputComp?.SkillInputMgr;
            _inSkyMethod ??= AccessTools.Method(typeof(ZSkillInputMgr), "playerIsInSky");
            if (mgr != null && _inSkyMethod != null) text += $"in the air {_inSkyMethod.Invoke(mgr, null)}";
            var player = StarOverlay.Ingame.Targeting.TargetAssistBridge.Manager()?.PlayerEnt;
            if (player != null) text += $", y {ZBattleUtils.GetTargetPos(player.Uuid, 0, false).y:0.00}";
            var current = Prop(ctrl, "CurrentCtrlBase");
            if (current != null)
            {
                text += $", actor state {Il2CppName(current)}";
                var charCtrl = Prop(current, "CharCtrl");
                if (charCtrl != null) text += $", grounded {Value(Prop(charCtrl, "IsGrounded"), 0)}";
            }

            if (ctrl is CharCtrlCompBase comp)
            {
                var opened = _gateUntil;
                _gateUntil = 0f;
                try
                {
                    text += $", CheckOnGround {comp.CheckOnGround()}";
                }
                finally
                {
                    _gateUntil = opened;
                }
            }
        }
        catch (Exception e)
        {
            text += " unreadable: " + e.Message;
        }

        return text;
    }

    static bool GatePlayer(object instance)
    {
        if (!GateOpen() || !OwnedByPlayer(instance)) return false;
        if (instance is PlayerCtrlComp) _playerCtrl = instance;
        return true;
    }

    static void LogGateInput(object __instance, int __0, SkillControlData __1, bool __2, bool __3)
    {
        if (OwnedByPlayer(__instance) && __instance is PlayerCtrlComp) _playerCtrl = __instance;
        if (GatePlayer(__instance)) GateLog($"PlayerCtrlComp.onInputSkill(slot {__0}, data {(__1 == null ? 0 : RowId(__1))}, active {__2}, indicator {__3}); {PlayerState(__instance)}");
    }

    static void LogGateInputForced(object __instance, int __0, SkillControlData __1, bool __2, bool __3)
    {
        if (GatePlayer(__instance)) GateLog($"PlayerCtrlComp.onInputSkillForceUsed(slot {__0}, data {(__1 == null ? 0 : RowId(__1))}, active {__2}, forced {__3})");
    }

    static void LogGateSkyComp(object __instance, SkillControlData __0, bool __result)
    {
        if (GatePlayer(__instance)) GateLog($"PlayerCtrlComp.CheckSkySkill(data {(__0 == null ? 0 : RowId(__0))}) => {__result}{(_spoofInFire ? " (inside the fire of an air/ground-list skill: 땅/공중 형태 answers true)" : "")}");
    }

    static void LogGateSkySkill(object __instance, SkillControlData __0, bool __result)
    {
        if (GatePlayer(__instance)) GateLog($"PlayerCtrlSkill.CheckSkySkill(data {(__0 == null ? 0 : RowId(__0))}) => {__result}{(_spoofInFire ? " (inside the fire of an air/ground-list skill: 땅/공중 형태 answers true)" : "")}");
    }

    static void LogGateCanSwitch(object __instance, int __0, bool __result)
    {
        if (GatePlayer(__instance)) GateLog($"CharCtrlCompBase.CanSwitchToSkillState({__0}) => {__result}");
    }

    static void LogGateNewSkill(object __instance, int __0, bool __result)
    {
        if (GatePlayer(__instance)) GateLog($"PlayerCtrlSkill.CanSwitchToNewSkill({__0}) => {__result}");
    }

    static void LogGateCanEnter(object __instance, Zproto.EActorState __0, ECheckEnterResult __result)
    {
        if (GatePlayer(__instance)) GateLog($"CtrlCompBase.CanEnterState({__0}) => {__result} (current {Il2CppName(Prop(__instance, "CurrentCtrlBase"))})");
    }

    static void LogGateTrySwitch(object __instance, Zproto.EActorState __0)
    {
        if (GatePlayer(__instance)) GateLog($"CtrlCompBase.TrySwitchState({__0}) (current {Il2CppName(Prop(__instance, "CurrentCtrlBase"))})");
    }

    static void LogGateStateChanged(object __instance, Zproto.EActorState __0, Zproto.EActorState __1)
    {
        if (OwnedByPlayer(__instance)) _playerCtrl = __instance;
        if (GatePlayer(__instance)) GateLog($"actor state {__0} -> {__1}");
    }

    static void LogGateCantInput(int __0, bool __result)
    {
        if (GateOpen()) GateLog($"ZSkillInputMgr.checkCantInput({__0}) => {__result}");
    }

    static void LogGateCanUsed(SkillControlData __0, bool __result)
    {
        if (GateOpen()) GateLog($"ZSkillInputMgr.checkSkillCanUsed(data {(__0 == null ? 0 : RowId(__0))}) => {__result}");
    }

    /// <summary>ZSkillShow has no owner entity (its Source is a data type): the show is the player's when its uuid is the one the player's stage just started with (ZEntityHelper.PlaySkillStage, checked by entity). It does not open the window.</summary>
    static void LogShowStage(int __0, int __1, long __2, bool __4)
    {
        if (InPlayWindow() && __2 != 0 && __2 == _playerStageUuid) PlayLog($"play: skill show stage {__0}, {__1}, {__2}, {__4}; {PlayState()}");
    }

    static void LogPlayStage(ZEntity __0, int __1, int __2, long __3, bool __5)
    {
        try
        {
            if (!IsPlayer(__0)) return;
            _playerStageUuid = __3;
            if (WatchStages.Contains(__1)) OpenFlashWindow();
            if (!InPlayWindow()) return;
            PlayLog($"play: skill stage of the player starts: {__1}, {__2}, {__3}, {__5}; {PlayState()}");
        }
        catch (Exception)
        {
        }
    }

    /// <summary>A hit the client shows (ZEntityHelper.SkillPlayBeHit / BulletPlayBeHit) while the play log is open: the hit entity, the show id, the category, the attacker (the player or another uuid: a bullet or summon), the hit index, client hit. At most 80 per window.</summary>
    static void LogHit(string kind, ZEntity entity, long showId, int category, long attacker, int hitIndex, bool clientHit)
    {
        if (!InPlayWindow() || _hitLogs >= 80) return;
        try
        {
            var player = StarOverlay.Ingame.Targeting.TargetAssistBridge.Manager()?.PlayerEnt;
            var self = player == null ? 0L : player.Uuid;
            if (kind == "skill" && attacker != self) return; // skill hits of others are not of interest; bullet hits are all kept (a tornado may be a bullet with its own uuid)
            _hitLogs++;
            PlayLog($"play: {kind} hit shown: target {(entity == null ? 0 : entity.Uuid)}, show {showId}, category {category}, attacker {(attacker == self ? "the player" : attacker.ToString())}, hit index {hitIndex}, client hit {clientHit}; {PlayState()}");
        }
        catch (Exception)
        {
        }
    }

    static void LogSkillHit(ZEntity __0, long __1, int __2, long __3, int __5, bool __9) => LogHit("skill", __0, __1, __2, __3, __5, __9);

    static void LogBulletHit(ZEntity __0, long __1, int __2, long __3, int __5, bool __9) => LogHit("bullet", __0, __1, __2, __3, __5, __9);

    /// <summary>A bullet entity starts its show (ZEntityHelper.PlayBullet) while the play log is open: its uuid and the bullet uuid.</summary>
    static void LogPlayBullet(ZEntity __0, long __1)
    {
        if (!InPlayWindow() || _hitLogs >= 80) return;
        try
        {
            _hitLogs++;
            PlayLog($"play: bullet show starts: entity {(__0 == null ? 0 : __0.Uuid)}, bullet {__1}; {PlayState()}");
        }
        catch (Exception)
        {
        }
    }
#endif

    /// <summary>
    /// The game really starts a skill (CharCtrlCompBase.UseSkill, a few milliseconds before its first "on the ground" check): when it is a skill of the air list, the answer "not on the ground" is open for that check. A try that the game only keeps
    /// in its input cache (a held key tries at every frame) does not get here, so the checks of the skill that is running (the landing that ends 예리한 찌르기) stay the game's own.
    /// </summary>
    static void BeforeCtrlUseSkill(SkillControlData __1)
    {
        if (__1 == null || (_airSkills.Count == 0 && _groundSkills.Count == 0)) return; // no fixed form chosen (or "전투 개선" off): the skill is not read
        var id = RowId(__1);
        if (_airSkills.Contains(id)) _stageUntil = Time.realtimeSinceStartup + 0.05f;
        else if (_groundSkills.Contains(id)) _groundStageUntil = Time.realtimeSinceStartup + 0.05f;
    }

    /// <summary>The game's stage condition "is the entity on the ground": while a skill of the sky list starts, the answer for the player is no (once), so the skill plays its sky stages; while a skill of the ground list starts, it is yes (once), so the skill plays its ground stages.</summary>
    static void AfterStageOnGround(ZEntity __0, ref bool __result)
    {
        if (_stageUntil <= 0f && _groundStageUntil <= 0f) return; // no fixed-form skill is starting: the game's answer stays, without asking the clock
        var now = Time.realtimeSinceStartup;
        if (now > _stageUntil) _stageUntil = 0f;             // a window that ran out unused is closed, so the next checks return at once
        if (now > _groundStageUntil) _groundStageUntil = 0f;
        var toAir = __result && now <= _stageUntil;          // a sky-form skill starts: not on the ground
        var toGround = !__result && now <= _groundStageUntil; // a ground-form skill starts: on the ground
        if (!toAir && !toGround) return;
        try
        {
            var player = StarOverlay.Ingame.Targeting.TargetAssistBridge.Manager()?.PlayerEnt;
            if (__0 == null || player == null || __0.Pointer != player.Pointer) return;
            __result = !__result;
            if (toAir) _stageUntil = 0f; // once: the later checks of the skill (landing) are the game's own
            else _groundStageUntil = 0f;
#if DEV_TOOLS
            PlayLog($"play: the stage condition 'on the ground' was answered {(toAir ? "no" : "yes")} for the player (땅/공중 형태 flipped the game's answer)");
#endif
        }
        catch (Exception)
        {
        }
    }

    /// <summary>The fire of a skill is over: the low-height check is the game's own again.</summary>
    static void AfterFire(ZSkillInputMgr __instance, SkillControlData skillEnt, ref bool __result)
    {
#if DEV_TOOLS
        if (_pressInProgress && !_repeating && !_firingCondition) StarOverlay.Ingame.Ui.StickerCache.Diag($"hold: the game's answer to the press of skill {RowId(skillEnt)}: took {__result}{(char)10}");
        if (GateOpen()) GateLog($"FirePlaySkillEvent(data {RowId(skillEnt)}) returned {__result}; {PlayerState(_playerCtrl)}");
#endif
        if (_firingCondition || !_spoofInFire) return;
        _spoofInFire = false;
#if DEV_TOOLS
        StarOverlay.Ingame.Ui.StickerCache.Diag($"air: the skill {RowId(skillEnt)} was fired; the game asked whether it may be played in the air {_checkAsked}x (it said {(_checkAsked > 0 ? _checkWas.ToString() : "-")}); the game took it {__result}; before: {_fireBefore}; after: {FireState(__instance, skillEnt)}{(char)10}");
#endif
    }

    /// <summary>
    /// The skill <paramref name="aData"/> is about to go out (a key press or a repeat): when its skill number is the A of a rule and the condition skill D of that rule can be used now, D is
    /// fired in its place by its skill number and A is not (true). Everything is by skill number: no key, slot or key event is involved, so a held key and a fast clicking behave alike.
    /// D turned down for a moment (another skill is running) is tried again by the caller, A does not take its place; only a D that the game has not taken for a whole second lets A go.
    /// </summary>
    static bool TryConditionFire(SkillControlData aData)
    {
        if (_firingCondition || !_active || _rules.Count == 0 || aData == null) return false; // the rules belong to "연속 입력"
        var idA = RowId(aData);
        if (idA <= 0) return false;
        foreach (var rule in _rules)
        {
            if (!rule.A.Contains(idA)) continue;
            if (rule.Buff > 0 && BuffStacks(rule.Buff) < rule.Stacks) continue; // a rule by a buff: only while the character has it (with enough stacks) at this press
            // the first of the rule's skills D (in their order) that shows in a slot and can be used now: a skill and its derived form take turns as the slot changes
            SkillControlData dData = null;
            ZSkillInputMgr mgr = null;
            var idD = 0;
            foreach (var d in rule.D)
            {
                if (!ConditionReady(d, out dData, out mgr)) continue;
                idD = d;
                break;
            }

            if (idD == 0) continue;
            var fired = false;
            _firingCondition = true;
            try
            {
                fired = mgr.FirePlaySkillEvent(dData, true, false, false);
            }
            finally
            {
                _firingCondition = false;
            }

            var now = Time.realtimeSinceStartup;
            if (now - _condLastTryAt > 0.5f) _condFailSince = 0f; // the turned-down tries must follow each other: an old one does not count
            _condLastTryAt = now;
            if (fired)
            {
                _condFailSince = 0f;
                Report(idD);
            }
            else if (_condFailSince == 0f) _condFailSince = now;
            else if (now - _condFailSince > 1f)
            {
#if DEV_TOOLS
                StarOverlay.Ingame.Ui.StickerCache.Diag($"rule: the game has not taken the condition skill {idD} for a second, the skill {idA} goes out{(char)10}");
#endif
                return false;
            }

            _condTried = true;
            _condFired = fired;
#if DEV_TOOLS
            StarOverlay.Ingame.Ui.StickerCache.Diag($"rule: the skill {idA} was about to go out, the condition skill {idD} was fired instead: the game took it {fired}{(char)10}");
            if (!fired) StarOverlay.Ingame.Ui.StickerCache.Diag($"rule: turned down: condition skill {idD} (play in sky {SafeSky(dData)}), skill {idA} (play in sky {SafeSky(aData)}){(char)10}");
#endif
            return true;
        }

        return false;
    }

    // the real key up: the hold of that key ends. The game's own release of a slot (cacheInput) does not come when the game turned the press down
    // (e.g. gliding), so without this a key let go in the air would be repeated on after landing
    static bool BeforeKeyUp(PlayerInputController __instance, InputActionEventArgs inputActionEventData)
    {
        if (_repeating || Held.Count == 0) return true;
        try
        {
            // only a hold whose physical key is unknown ends here, by the action of the key up. The others end when their own key is up (Tick): the slot the
            // controller names at a key up is the one pressed LAST, so a key let go just after the next one was pressed must not end the next one
            var action = inputActionEventData == null ? 0 : inputActionEventData.ActionId;
            if (action != 0)
            {
#if DEV_TOOLS
                foreach (var hold in Held)
                    if (hold.Keys.Length == 0 && hold.ActionId == action)
                        StarOverlay.Ingame.Ui.StickerCache.Diag($"hold: ended by a key up of its action {action} (slot {hold.Slot}, skill {hold.Skill}, key unknown){(char)10}");
#endif
                Held.RemoveAll(hold => hold.Keys.Length == 0 && hold.ActionId == action);
            }
        }
        catch (Exception)
        {
        }

        return true;
    }

    // the game says which slot the pressed key is (AttackPressIdx, the same number as the slot of updateSlotPress), also when it cannot use the skill now:
    // that is the key's identity for the release. A press that is no skill key (nothing pressed, no slot) does not hold anything.
    static void AfterKeyDown(PlayerInputController __instance)
    {
        _pressInProgress = false;
        if (!_active)
        {
            PressHolds.Clear(); // only the plugin "전투 개선" is on: no key is held on for a repeat
            return;
        }

        try
        {
            var slot = __instance.AttackPressIdx;
            var pressing = __instance.IsAttackPress;
            var keysDown = pressing && slot > 0 && !_injecting ? KeysPressedThisFrame() : Array.Empty<KeyCode>(); // our stand-in press of an unhandled key: no key went down in this frame

            if (pressing && slot > 0 && PressHolds.Count == 0)
            {
                // the game turned the key down before it looked for the skill (e.g. in the air): the key is held all the same, so it is tried again until the game takes it
                SkillOfSlot.TryGetValue(slot, out var known);
                var waiting = new Hold { Controller = __instance, Args = _pressArgs, ActionId = ActionOf(_pressArgs), Keys = keysDown, Slot = slot, Skill = known, Repeat = known > 0 ? _skills.Contains(known) : _skills.Count > 0, Since = Time.realtimeSinceStartup }; // a slot never taken before has no known skill: it is tried, and a skill that is not switched on is stopped when the game gives it
                Held.RemoveAll(other => other.Slot == slot);
                Held.Add(waiting);
#if DEV_TOOLS
                StarOverlay.Ingame.Ui.StickerCache.Diag($"hold: the game gave no fire for the press of slot {slot} (the skill last taken there: {known}); repeat {waiting.Repeat}{(char)10}");
#endif
            }

            foreach (var hold in PressHolds.ToArray())
            {
                if (!pressing || slot <= 0)
                {
                    Held.Remove(hold);
                    continue;
                }

                hold.Slot = slot;
                hold.Controller = __instance;
                hold.Args = _pressArgs;
                hold.ActionId = ActionOf(_pressArgs);
                hold.Keys = keysDown;
                Held.RemoveAll(other => !ReferenceEquals(other, hold) && other.Slot == slot); // an older hold of the same key is replaced
            }
        }
        catch (Exception)
        {
        }

        PressHolds.Clear();
    }

    // the game fires the skill of a pressed key whether it can be used now or not (a cooldown, another skill still running): the key is held from
    // here on, so it keeps being fired like a fast clicking until the game takes it, also when the first input found no use
    static bool BeforeFire(ZSkillInputMgr __instance, SkillControlData skillEnt, ref bool __result)
    {
        try
        {
#if DEV_TOOLS
            if (_active || _combat) OpenGate(skillEnt, _repeating || _firingCondition);
#endif
            if (_firingCondition) return true;
            if (!_active && !_combat) return true; // both plugins are off (the hooks stay in): nothing to do, and no reading of the skill
            if (skillEnt != null && !_spoofInFire && (_airSkills.Count > 0 || _groundSkills.Count > 0) && FixedFormSkill(RowId(skillEnt)))
            {
                // a skill of the air list: while the game fires it, the low-height check lets it be played in the air, and the first "on the ground" check of its stages (a fraction of a second later) says no, so it plays its sky stages.
                // A skill of the ground list the same way: while the game fires it, the low-height check (the least height of its sky form) lets it start in the air too, low over the ground; its stages then
                // play the ground form by the "on the ground" check that answers yes. Only inside this fire: every other check and every other entity stays the game's own.
                _spoofInFire = true;
                _checkAsked = 0;
#if DEV_TOOLS
                _playWindowUntil = Time.realtimeSinceStartup + 1.5f;
                _conditionLogs = 0;
                _fireBefore = FireState(__instance, skillEnt);
#endif
            }

            if (_repeating)
            {
                // the skill that is about to go out is the A of a rule and its condition skill can be used: the condition skill goes out instead. The game is told the skill was fired, so that it does
                // not keep the turned-down input in its own input cache and fire it by itself later
                if (TryConditionFire(skillEnt))
                {
                    __result = true;
                    return false;
                }

                // our own repeat: the game found the skill the key means now; one that is not switched on is not fired
                var id = RowId(skillEnt);
                _repeatSkill = id;
                if (id > 0 && !_skills.Contains(id))
                {
                    _skipped = true;
                    return false;
                }

                return true;
            }

            if (!_pressInProgress || skillEnt == null) return true;
            if (_injecting) _injectFired = true;
            _lastFire = skillEnt;
            if (!_active && !_combat) return true;
            Report(RowId(skillEnt)); // a press is a use also when the game does not take it here (e.g. the skill is swapped for a condition skill)
            if (_active)
            {
                var key = skillEnt.Pointer.ToInt64();
                SlotOfData.TryGetValue(key, out var slot);
                if (!SlotOfData.ContainsKey(key)) slot = -1; // not known yet: it is learned when the game takes a press of it
                if (!SkillOfData.TryGetValue(key, out var skill)) skill = RowId(skillEnt);
                var hold = new Hold { Mgr = __instance, Data = skillEnt, Slot = slot, Skill = skill, Repeat = _skills.Contains(skill), Since = Time.realtimeSinceStartup };
                AddHold(hold);
                PressHolds.Add(hold);
#if DEV_TOOLS
                StarOverlay.Ingame.Ui.StickerCache.Diag($"hold: press of skill {RowId(skillEnt)} (slot {slot}, learned skill {skill}); repeat {hold.Repeat}{(char)10}");
#endif
            }

            if (TryConditionFire(skillEnt))
            {
                __result = true; // a real press of the A of a rule (the key is held from here on as before: its repeat goes through the same swap)
                return false;
            }

        }
        catch (Exception e)
        {
            Fail("fire: " + e.Message);
        }

        return true;
    }

    /// <summary>The keys and mouse buttons that went down in this frame (the press the game is handling now).</summary>
    static KeyCode[] KeysPressedThisFrame()
    {
        try
        {
            _allKeys ??= (KeyCode[])Enum.GetValues(typeof(KeyCode));
            var down = new List<KeyCode>();
            foreach (var key in _allKeys)
                if (key != KeyCode.None && Input.GetKeyDown(key)) down.Add(key);
            return down.ToArray();
        }
        catch (Exception)
        {
            return Array.Empty<KeyCode>();
        }
    }

    static bool IsStillDown(Hold hold)
    {
        if (hold.ByGame) return ActionDown(hold.ActionId); // made by our stand-in press: the game's input (or a key its setting binds to the action) says whether its action is down
        if (hold.Keys.Length == 0) return Input.anyKey; // the key could not be told: at least some key must be down
        foreach (var key in hold.Keys)
            if (Input.GetKey(key)) return true;
        return false;
    }

    static int ActionOf(object args)
    {
        try
        {
            return args is InputActionEventArgs typed ? typed.ActionId : 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    static void AddHold(Hold hold)
    {
        Held.RemoveAll(h => (h.Data != null && (ReferenceEquals(h.Data, hold.Data) || h.Data.Pointer == hold.Data.Pointer)) || (hold.Slot >= 0 && h.Slot == hold.Slot));
        Held.Add(hold);
    }

    /// <summary>The skill id in the data of a skill (its table row), 0 when it cannot be read.</summary>
    static int RowId(SkillControlData data)
    {
        try
        {
            _rowProperty ??= typeof(SkillControlData).GetProperty("SkillRow");
            var row = _rowProperty?.GetValue(data);
            if (row == null) return 0;
            _idProperty ??= row.GetType().GetProperty("Id");
            return _idProperty?.GetValue(row) is int id ? id : 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    static void BeforeSlotPress(ZSkillInputMgr __instance, int slotId, int skillId)
    {
        try
        {
            if (_repeating)
            {
                _repeatTaken = true; // the game took our repeat: the key was usable
                return;
            }

            if ((!_active && !_combat) || !_pressInProgress || _lastFire == null) return; // a replay of the game's input cache is no key press
            Report(skillId);
            if (!_active) return;
            var key = _lastFire.Pointer.ToInt64();
            if (SlotOfData.Count > 256) { SlotOfData.Clear(); SkillOfData.Clear(); } // the game makes new skill data now and then: the old pointers are not kept for ever
            SkillOfSlot[slotId] = skillId;
            SlotOfData[key] = slotId; // learned: the slot of this skill's data and the real skill id of this press
            SkillOfData[key] = skillId;
            var hold = new Hold { Mgr = __instance, Data = _lastFire, Slot = slotId, Skill = skillId, Repeat = _skills.Contains(skillId), Since = Time.realtimeSinceStartup };
            AddHold(hold);
            PressHolds.Clear();
            PressHolds.Add(hold);
        }
        catch (Exception e)
        {
            Fail("press: " + e.Message);
        }
    }

    // the game reports the key that was let go with its slot: the key held before it carries on
    static void BeforeRelease(int slotId)
    {
        if (_repeating || Held.Count == 0) return; // nothing is held: nothing to end
        // The game calls this to put the input of a slot in its cache: when the key is let go, but also while it is still held (the basic attack held for its combo, measured: the call came 180 ms after the press).
        // A key that is still down is not let go, so only a hold whose key is up (or whose key is not known) is ended here; the others end by themselves when their key is up (Tick).
#if DEV_TOOLS
        foreach (var hold in Held)
            if (hold.Slot == slotId && hold.Keys.Length > 0 && IsStillDown(hold))
                StarOverlay.Ingame.Ui.StickerCache.Diag($"hold: kept, the game's cacheInput (slot {slotId}, skill {hold.Skill}) came while its key is still down{(char)10}");
#endif
        Held.RemoveAll(hold => hold.Slot == slotId && (hold.Keys.Length == 0 || !IsStillDown(hold)));
    }

    static void Report(int skillId)
    {
        if (skillId <= 0) return;
        var now = Time.realtimeSinceStartup;
        if (Reported.TryGetValue(skillId, out var last) && now - last < 2f) return;
        Reported[skillId] = now;
        _link?.Send(new Envelope { T = MessageType.Cmd, Cmd = new CommandDto { Window = "skill.repeat", Action = CommandAction.SkillPressed, Key = skillId.ToString() } });
    }

    public static void Stop()
    {
        Held.Clear();
        _target = null;
        _earlyTries = 0;
        _retry = false;
    }

    /// <summary>Every frame: fires the key that decides again when its interval is over.</summary>
    public static void Tick()
    {
        WatchUnhandledKeys();
        if (Held.Count == 0) return;

        var now = Time.realtimeSinceStartup;
        if (!_active || !Application.isFocused)
        {
            Stop();
            return;
        }

        // a hold lasts only while its own key or mouse button is physically down. What the game did not tell us (a key let go while the character was
        // dead or the input was cut off) must not be repeated on. A short moment of grace covers the frame of the press itself.
        foreach (var hold in Held.ToArray())
        {
            if (IsStillDown(hold)) hold.NoKeySince = -1f;
            else if (hold.Keys.Length > 0)
            {
#if DEV_TOOLS
                StarOverlay.Ingame.Ui.StickerCache.Diag($"hold: ended, its key is up (slot {hold.Slot}, skill {hold.Skill}){(char)10}");
#endif
                Held.Remove(hold); // its own key is up: it ends at once
            }
            else if (hold.NoKeySince < 0f) hold.NoKeySince = now;
            else if (now - hold.NoKeySince > 0.15f)
            {
#if DEV_TOOLS
                StarOverlay.Ingame.Ui.StickerCache.Diag($"hold: ended, no key is down for 0.15 s and its key is unknown (slot {hold.Slot}, skill {hold.Skill}){(char)10}");
#endif
                Held.Remove(hold); // the key is unknown: no key at all for a moment
            }
        }

        if (Held.Count == 0)
        {
            _target = null;
            return;
        }

        var top = Held[Held.Count - 1];
        if (!top.Repeat || now - top.Since > MaxHoldSeconds)
        {
#if DEV_TOOLS
            if (!top.Noted)
            {
                top.Noted = true;
                StarOverlay.Ingame.Ui.StickerCache.Diag($"hold: not repeated (slot {top.Slot}, skill {top.Skill}): repeat {top.Repeat}, held {now - top.Since:0.0}s{(char)10}");
            }
#endif
            _target = null; // this key (or none) decides: nothing is repeated, the one before it waits
            return;
        }

        if (!ReferenceEquals(top, _target))
        {
            _target = top; // another key took over (or the first one starts): its first repeat comes one interval later, as a smooth carry on
            _next = now + _interval / 1000f;
            _earlyTries = 0;
            _airWaitTries = 0;
            _retry = false;
            return;
        }

        if (_lateStage)
        {
            // the UseSkill of the last try entered its first stage a moment later (outside the call): the skill did start, so the tries at every frame stop and the interval counts from now
            _lateStage = false;
            _usedAt = 0f;
            if (_airWaitTries > 0)
            {
#if DEV_TOOLS
                PlayLog($"repeat: skill {top.Skill}: its stage was entered just after the try, counted as started after {_airWaitTries} tries, {(now - _airWaitSince) * 1000f:0} ms");
#endif
                _airWaitTries = 0;
                _next = now + _interval / 1000f;
                _inputAt = now;
                _retry = false;
                _earlyTries = 0;
                return;
            }
        }

        // the inputs of the repeat come at the interval (the pre-input never moves them); a turned-down try inside the window of the last input is tried again at the next frame
        var regular = now >= _next;
        if (!regular && !_retry) return;
        if (regular)
        {
            _next = now + _interval / 1000f;
            _inputAt = now; // every input starts the window again
        }

        var current = top;
#if DEV_TOOLS
        if (!current.Noted && current.Args != null && ActionOf(current.Args) != current.ActionId)
        {
            current.Noted = true;
            StarOverlay.Ingame.Ui.StickerCache.Diag($"hold: the event kept from the key down now says action {ActionOf(current.Args)}, it said {current.ActionId} at the press (slot {current.Slot}, skill {current.Skill}){(char)10}");
        }
#endif
        if (SlotIsEmpty(current))
        {
#if DEV_TOOLS
            StarOverlay.Ingame.Ui.StickerCache.Diag($"repeat: the slot of the held key shows no skill, nothing is pressed{(char)10}");
#endif
            _earlyTries = 0;
            _retry = false;
            return;
        }

        _repeating = true;
        _repeatTaken = false;
        _repeatUsed = false;
        _repeatStaged = false;
        _repeatSkill = 0;
        _condTried = false;
#if DEV_TOOLS
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        try
        {
            _skipped = false;
            if (current.Controller != null && current.Args != null)
            {
                // a fast clicking: let go, then press again. A key that stays down never lets the game go on to the next step of a skill
                // (the chase 질풍 찌르기 → 공중 반격), a click does. The press finds the skill of the key as it is now (a derived skill that is gone is not fired).
                var processAttacks = _processAttacks ??= AccessTools.Method(typeof(PlayerInputController), "processAttacks");
                processAttacks.Invoke(current.Controller, new[] { current.Args, false });
                processAttacks.Invoke(current.Controller, new[] { current.Args, true });
            }
            else
                current.Mgr.FirePlaySkillEvent(current.Data, true, false, false);
            if (_skipped)
            {
#if DEV_TOOLS
                StarOverlay.Ingame.Ui.StickerCache.Diag($"hold: stops repeating, the slot {current.Slot} shows a skill that is not switched on{(char)10}");
#endif
                current.Repeat = false;
            }
            if (_condTried) _repeatTaken = _condFired; // a condition skill went out in place of the key: whether the game took IT decides, so a turned-down one is tried again at the next frame
            _failures = 0;
            // in the air the game takes a press into its input cache (FirePlaySkillEvent true, updateSlotPress) but may not start the skill, e.g. 공중 반격 that ended in the air, low over the ground:
            // the skill starts only from a press after the landing (measured: the cached press is not played at the landing). Such a try counts as turned down, so the pre-input tries at every frame
            // and the skill goes out in the first frame after the landing, not up to one interval later. The game's own switch from the fall to a skill (CanSwitchToSkillState) decides as ever; it turns
            // a skill down while the fall state lasts close over the ground (measured: below about 0.48 m, and in the frame of the landing, grounded but still falling), so "in the air" is the
            // game's answer or the fall state. Only for a skill of the fixed forms of "전투 개선" (the air list and the ground list) and for a condition skill that went out in place of the key;
            // every other skill, and a try on the ground, counts as before.
            // "Started" is the first stage entered, not UseSkill alone; a UseSkill without a stage in the call is remembered for a moment, and a stage entered right after it counts too (Tick).
            var reallyStarted = RepeatStarted;
            if (_repeatUsed && !reallyStarted) _usedAt = now;
            var cachedInAir = _repeatTaken && _startHooked && !reallyStarted && (_condTried || FixedFormSkill(_repeatSkill));
            var falling = false;
            if (cachedInAir) cachedInAir = PlayerInSky(current) || (falling = PlayerFalling());
            if (cachedInAir)
            {
#if DEV_TOOLS
                if (_airWaitTries == 0)
                {
                    _airWaitSince = now;
                    PlayLog($"repeat: skill {(_condTried ? "(condition skill in place of " + current.Skill + ")" : _repeatSkill.ToString())}: the game took the repeat into its input cache but did not start it ({(falling ? "the player is in the fall state on the ground" : "the player is in the air")}): tried again at every frame");
                }
#endif
                _airWaitTries++;
                _repeatTaken = false;
            }
            else if (_airWaitTries > 0 && _repeatTaken)
            {
#if DEV_TOOLS
                PlayLog($"repeat: skill {current.Skill}: {(reallyStarted ? "started" : "taken")} after {_airWaitTries} tries the game only cached in the air, {(now - _airWaitSince) * 1000f:0} ms (in the air now {PlayerInSky(current)}, falling {PlayerFalling()})");
#endif
                _airWaitTries = 0;
            }
            // pre-input: a repeat the game turned down (a cooldown, another skill still running) is tried again at the very next frame as long as the window of the last input has not run out,
            // so the skill goes out in the first frame it is usable and not up to one interval late. Every input of the interval starts the window again, so a window as long as the interval
            // keeps it going whatever the cooldown. Only a key whose slot the game has taken before is tried so (it is known to reach updateSlotPress). When the game takes the repeat,
            // the interval goes on from that moment.
            if (_repeatTaken)
            {
                _next = now + _interval / 1000f;
                _inputAt = now;
                _retry = false;
#if DEV_TOOLS
                if (_earlyTries > 0) StarOverlay.Ingame.Ui.StickerCache.Diag($"repeat: skill {current.Skill} was taken after {_earlyTries} early tries in {(now - _earlyFirstAt) * 1000f:0} ms{(char)10}");
#endif
                _earlyTries = 0;
            }
            else if (_early && !_skipped && current.Slot > 0 && now - _inputAt <= _earlyWindow)
            {
                _retry = true;
                _earlyTries++;
#if DEV_TOOLS
                if (_earlyTries == 1) _earlyFirstAt = now;
                _earlyCalls++;
                _earlyTicks += System.Diagnostics.Stopwatch.GetTimestamp() - started;
#endif
            }
            else
            {
                _retry = false;
                _earlyTries = 0;
            }
        }
        catch (Exception e)
        {
            Held.Remove(current);
            if (++_failures >= MaxFailures) Fail("repeat call failed: " + e.Message);
        }
        finally
        {
            _repeating = false;
        }

#if DEV_TOOLS
        if (_earlyCalls > 0 && now >= _earlyLogAt)
        {
            _earlyLogAt = now + 2f;
            var microseconds = _earlyTicks * 1_000_000.0 / System.Diagnostics.Stopwatch.Frequency;
            StarOverlay.Ingame.Ui.StickerCache.Diag($"repeat: {_earlyCalls} early tries, {microseconds / _earlyCalls:0} us each, {microseconds / 1000.0:0.0} ms in all{(char)10}");
            _earlyCalls = 0;
            _earlyTicks = 0;
        }
#endif
    }

    static void Fail(string reason)
    {
        _off = true;
        _active = false;
        Stop();
        Plugin.L.LogWarning("skill repeat is off: " + reason);
        _link?.Send(new Envelope { T = MessageType.Err, Error = "연속 입력을 껐습니다: " + reason });
    }
}
