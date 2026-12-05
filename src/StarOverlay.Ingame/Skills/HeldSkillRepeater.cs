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
static partial class HeldSkillRepeater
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

    // the development build's extra code (logs, diagnostics) lives in HeldSkillRepeater.Dev.cs; without it these calls are not in the program
    static partial void PatchPlayLog();
    static partial void DevProveKeyIds(int action, KeyWatch watch, bool down, bool mouse);
    static partial void DevFocusBack(bool focusBack, ZInputManager input, bool anyKey);
    static partial void DevUnhandledLog(float now, int action, KeyWatch watch, bool gameDown, bool physicalDown, ZInputManager input, bool anyKey);
    static partial void DevPressForGame(string result, int action, bool gameDown);
    static partial void DevConditionReady(int id, SkillControlData data, bool usable);
    static partial void DevCounterFollowUpOff();
    static partial void DevStageOnGround(bool toAir);
    static partial void DevFormUse(object instance, int id, bool air, bool ground);
    static partial void DevFormCheck(ZEntity entity, bool original, bool changed, string window);
    static partial void DevAfterFire(SkillControlData skillEnt, bool __result);
    static partial void DevAfterFireAir(ZSkillInputMgr __instance, SkillControlData skillEnt, bool __result);
    static partial void DevConditionRule(int idA, int index, Rule rule, int stacks, int idD);
    static partial void DevConditionOutcome(int idA, string outcome);
    static partial void DevOutsideFire(SkillControlData skillEnt);
    static partial void DevRuleBuff(int buffId, string text);
    static partial void DevConditionGiveUp(int idD, int idA);
    static partial void DevConditionFired(int idA, int idD, bool fired, SkillControlData dData, SkillControlData aData);
    static partial void DevKeyUpEnded(int action);
    static partial void DevNoFire(int slot, int known, Hold waiting);
    static partial void DevOpenGate(SkillControlData skillEnt);
    static partial void DevDirectUse(SkillControlData skillEnt, ref bool used);
    static partial void DevAirFire(ZSkillInputMgr __instance, SkillControlData skillEnt);
    static partial void DevHoldPress(SkillControlData skillEnt, int slot, int skill, Hold hold);
    static partial void DevCacheInput(int slotId);
    static partial void DevHoldEnded(Hold hold);
    static partial void DevHoldEndedNoKey(Hold hold);
    static partial void DevNotRepeated(Hold top, float now);
    static partial void DevStageLate(Hold top, float now);
    static partial void DevEventKept(Hold current);
    static partial void DevSlotEmpty();
    static partial void DevSkipped(Hold current);
    static partial void DevAirWaitStart(float now, Hold current, bool falling);
    static partial void DevAirWaitEnd(float now, Hold current, bool reallyStarted);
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
        if (_active || _combat) PatchPlayLog();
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
        if (_active || _combat) PatchPlayLog();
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

    static void Fail(string reason)
    {
        _off = true;
        _active = false;
        Stop();
        Plugin.L.LogWarning("skill repeat is off: " + reason);
        _link?.Send(new Envelope { T = MessageType.Err, Error = "연속 입력을 껐습니다: " + reason });
    }
}
