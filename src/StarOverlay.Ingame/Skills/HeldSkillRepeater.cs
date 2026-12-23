using System;
using System.Collections.Generic;
using HarmonyLib;
using Panda.ZGame;
using Panda.ZInput;
using StarOverlay.Ingame.Protocol;
using UnityEngine;
using static StarOverlay.Ingame.Skills.SkillGame;

namespace StarOverlay.Ingame.Skills;

/// <summary>
/// Plugin "연속 입력": while the key of a skill the player chose is held, the game's own "fire this skill" call is made again at an interval.
/// The game decides every time whether the skill can be used (cooldown, animation) and keeps its own input cache, exactly as for a key press.
/// No key is simulated and nothing is sent to the server by us. It does nothing until the service says the plugin is loaded, and it stops
/// when the key is let go or the game loses the focus (an error of a single call, e.g. in a lag, only drops that try).
/// Several keys can be held: the key pressed last decides. While it is held only it is repeated (nothing, when it is a skill that is not switched on);
/// when it is let go, the key held before it carries on.
/// The skill parts of "전투 개선" are CombatForms (it shares the hook of FirePlaySkillEvent with this class, see there); from that plugin this class only reports the skills pressed (<see cref="ReportPresses"/>).
/// </summary>
static partial class HeldSkillRepeater
{
    const int MaxFailures = 3;

    static readonly object Gate = new();
    static HashSet<int> _skills = new();
    static int _interval = RepeatDto.DefaultInterval;
    static float _inputAt;            // when the last input of the repeat was made (the schedule of the interval, not the tries of the pre-input)
    static bool _retry;               // the last try was turned down inside the window: the next frame tries again
    static bool _early = true;  // the pre-input: a repeat the game turned down is tried again at the next frame (the settings window switches it)
    static bool _repeatTaken;   // set by updateSlotPress while our own repeat is made: the game found the skill usable
    static int _earlyTries;     // repeats the game turned down in a row for the key that decides (they are tried again at the next frame, not one interval later)

    static bool _active;           // the plugin "연속 입력" is on (its repeat and its conditional rules work)
    static bool _buffRules;        // a rule by a buff is set (the buffs added to the player are watched)
    static bool _pressReport;      // another plugin ("전투 개선") lists the skills pressed: the press hooks are in and report the presses, nothing else
    static bool _patched;
    static bool _off;          // "연속 입력" (and with it the report of the presses) switched off when its hooks could not be put in; "전투 개선" is not touched
    /// <summary>
    /// A time window that must hold at least two frames: at 10 fps (100 ms a frame, with longer ones in between) a window of 50 ms would end before the next frame comes and a try that should be made
    /// again at the next frame would wait for the next interval instead. The window used is the longer of its own length and two of the last frame (at most a second); at a normal frame rate that is its own length.
    /// </summary>
    static float FrameMargin => Math.Min(Time.unscaledDeltaTime * 2f, 1f);

    static float _troubleAt = -100f; // when an error of a hook or a repeat was last written to the game's log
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
        public bool Stale;   // its last repeat threw and nothing is left to call: kept while the key is down, and the watch of unhandled keys makes a fresh one from the game's input (which replaces it)
        public float LookAt; // a hold that is not repeated (its slot shows a skill that is not switched on): when its slot is looked at again
    }

    // what is learned from the keys that went through: the slot and the skill id (the game's real one, a combo changes it) of a skill's data object
    static readonly Dictionary<long, int> SlotOfData = new();
    static readonly Dictionary<long, int> SkillOfData = new();
    static readonly Dictionary<int, int> SkillOfSlot = new(); // the skill a slot had when the game last took a press of it (for a press the game turns down before it looks for the skill)
    static object _pressController; // the controller and the key event of the key down that is being handled
    static object _pressArgs;
    static System.Reflection.MethodInfo _processAttacks;
    static bool _skipped;        // a repeat found that the slot now holds a skill that is not switched on

    static readonly List<Hold> Held = new(); // in the order the keys were pressed: the last one decides
    static readonly List<Hold> PressHolds = new(); // the holds made while the game handled the key that was just pressed
    static Hold _target;                     // the key that was repeated at the last look
    static float _next;
    static KeyCode[] _allKeys;

    static readonly Dictionary<int, float> Reported = new();

    // the development build's extra code (logs, diagnostics) lives in HeldSkillRepeater.Dev.cs; without it these calls are not in the program
    static partial void SyncPlayLog(bool needed);
    static partial void DevFrameTest();
    static partial void DevProveKeyIds(int action, KeyWatch watch, bool down, bool mouse);
    static partial void DevFocusBack(bool focusBack, ZInputManager input, bool anyKey);
    static partial void DevUnhandledLog(float now, int action, KeyWatch watch, bool gameDown, bool physicalDown, ZInputManager input, bool anyKey);
    static partial void DevPressForGame(string result, int action, bool gameDown);
    static partial void DevConditionReady(int id, SkillControlData data, bool usable);
    static partial void DevConditionRule(int idA, int index, Rule rule, int stacks, int idD);
    // what became of a press for the rules (the text is made in HeldSkillRepeater.Dev.cs, only while the packet viewer is on)
    const int OutcomeGaveUp = 0, OutcomeFired = 1, OutcomeGaveUpWait = 2, OutcomeNoRule = 3;
    static partial void DevConditionOutcome(int idA, int what, int idD = 0, bool fired = false);
    static partial void DevConditionWait(int idA, int idD);
    static partial void DevWaitCheck(int idA, int idD, bool shownOff);
    static partial void DevOutsideFire(SkillControlData skillEnt);
    static partial void DevRuleBuff(int buffId, string text);
    static partial void DevConditionGiveUp(int idD, int idA);
    static partial void DevConditionFired(int idA, int idD, bool fired, SkillControlData dData, SkillControlData aData);
    static partial void DevKeyUpEnded(int action);
    static partial void DevNoFire(int slot, int known, Hold waiting);
    static partial void DevOpenGate(SkillControlData skillEnt);
    static partial void DevHoldPress(SkillControlData skillEnt, int slot, int skill, Hold hold);
    static partial void DevCacheInput(int slotId);
    static partial void DevHoldEnded(Hold hold);
    static partial void DevHoldEndedNoKey(Hold hold);
    static partial void DevNotRepeated(Hold top, float now);
    static partial void DevEventKept(Hold current);
    static partial void DevSlotEmpty();
    static partial void DevSkipped(Hold current);
    static partial void DevEarlyTaken(Hold current, float now);
    static partial void DevEarlyReport(float now);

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
            // the conditional rules belong to "연속 입력": by a buff first (the more particular condition), then by a skill, each in the order of its list
            var rules = new List<Rule>();
            if (_active)
            {
                rules.AddRange(ParseBuffRules(dto.BuffRules));
                rules.AddRange(ParseRules(dto.Rules));
            }

            _rules = rules;
            _buffRules = rules.Exists(rule => rule.Buff > 0);
        }

        HookIfNeeded();
        if (!_active) Stop();
        foreach (var hold in Held) hold.Repeat = hold.Skill > 0 ? _skills.Contains(hold.Skill) : _skills.Count > 0; // a switch changes what a held key does at once
    }

    /// <summary>
    /// The service told whether "전투 개선" is on (called on the game's main thread): while it is, the press hooks are in also without "연속 입력" and report the skills pressed (its list of skills to choose from).
    /// Its skills of a fixed form are CombatForms.Apply; a failure of these hooks switches off only "연속 입력" and the report, never CombatForms.
    /// </summary>
    public static void ReportPresses(bool on, PipeLink link)
    {
        lock (Gate)
        {
            _link = link;
            _pressReport = on && !_off;
        }

        HookIfNeeded();
    }

    /// <summary>
    /// The press hooks (and in a development build the play log, while the packet viewer is on) are in while one of the two plugins needs them and are taken out when neither does; the hook of the
    /// buffs only while "연속 입력" has a rule by a buff.
    /// </summary>
    static void HookIfNeeded()
    {
        var needed = _active || _pressReport;
        if (needed && !_patched) Patch();
        else if (!needed && _patched && !_off) Unhook();
        SetBuffHook(_active && _buffRules);
        SyncPlayLog(needed);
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

    /// <summary>
    /// An error while the game runs (a hook or a repeat threw, e.g. in a lag or a scene change): written to the game's log at most once in ten seconds, and nothing is switched off. A held key
    /// goes on being tried; only the hooks that could not be put in at all switch the plugin off (<see cref="Fail"/>).
    /// </summary>
    static void Trouble(string reason)
    {
        var now = Time.realtimeSinceStartup;
        if (now - _troubleAt < 10f) return;
        _troubleAt = now;
        Plugin.L.LogWarning("skill repeat: " + reason);
    }

    /// <summary>The hooks of the presses could not be put in: "연속 입력" and the report of the presses are off until the game is started again. "전투 개선" (CombatForms) has hooks of its own and goes on.</summary>
    static void Fail(string reason)
    {
        var what = _active ? "연속 입력" : "최근 사용 스킬 기록";
        _off = true;
        _active = false;
        _pressReport = false;
        Stop();
        SetBuffHook(false);
        Plugin.L.LogWarning("skill repeat is off: " + reason);
        _link?.Send(new Envelope { T = MessageType.Err, Error = what + "을 껐습니다: " + reason });
    }
}
