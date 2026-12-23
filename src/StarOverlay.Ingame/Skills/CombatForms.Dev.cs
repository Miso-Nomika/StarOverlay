#if DEV_TOOLS
using System;
using Panda.ZGame;
using UnityEngine;
using static StarOverlay.Ingame.Skills.SkillGame;

namespace StarOverlay.Ingame.Skills;

/// <summary>Development build only: the logs of "전투 개선"'s skill parts (form-diag.txt, and lines of the shared play log of HeldSkillRepeater.Dev.cs).</summary>
static partial class CombatForms
{
    static int _formDiagLines;
    static string _formDiagPath;

    /// <summary>One line of form-diag.txt (%LOCALAPPDATA%\StarOverlay, like condition-diag.txt: the game folder may not be writable): "HH:mm:ss.fff text", at most 3000 lines per run of the game, only while the packet viewer is on.</summary>
    static void FormLog(string text)
    {
        if (!StarOverlay.Ingame.Ui.StickerCache.DevLogActive || _formDiagLines >= 3000) return;
        _formDiagLines++;
        try
        {
            if (_formDiagPath == null)
            {
                var folder = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StarOverlay");
                System.IO.Directory.CreateDirectory(folder);
                _formDiagPath = System.IO.Path.Combine(folder, "form-diag.txt");
            }

            var bytes = System.Text.Encoding.UTF8.GetBytes($"{DateTime.Now:HH:mm:ss.fff} {text}{Environment.NewLine}");
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            using (var file = new System.IO.FileStream(_formDiagPath, System.IO.FileMode.Append, System.IO.FileAccess.Write, System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete))
                file.Write(bytes, 0, bytes.Length);
            Perf.Add(Perf.Slot.DiagWrite, started);
        }
        catch (Exception)
        {
        }
    }

    static float _formUseAt;
    static int _formUseId;
    static string _formUseKind = "";
    static int _formChecks;
    static int _formChanged;

    /// <summary>
    /// 땅/공중 진단 (written only while the packet viewer is on, into %LOCALAPPDATA%\StarOverlay\form-diag.txt, lines starting "form:"): the player's own character really started a skill of the air or ground list. The line says how many checks of "on the ground"
    /// the previous such skill had and how many of them were changed, so a skill whose window got no check (or whose check came after the window) shows up. Also the lists the plugin gave, to see a stale list after a spec change.
    /// </summary>
    static partial void DevFormUse(int id, bool air, bool ground)
    {
        if (!StarOverlay.Ingame.Ui.StickerCache.DevLogActive) return;
        try
        {
            var previous = _formUseId > 0 ? $"; the one before (skill {_formUseId}, {_formUseKind}): {_formChecks} checks of the player, {_formChanged} changed" : "";
            var kind = air ? "air list (sky form)" : ground ? "ground list (ground form)" : "?";
            FormLog($"form: t {Time.realtimeSinceStartup:0.000} UseSkill {id} by the player: {kind}; window opened {(int)(WindowSeconds * 1000)} ms; air list {_airSkills.Count}, ground list {_groundSkills.Count}{previous}");
            _formUseAt = Time.realtimeSinceStartup;
            _formUseId = id;
            _formUseKind = kind;
            _formChecks = 0;
            _formChanged = 0;
        }
        catch (Exception)
        {
        }
    }

    /// <summary>
    /// A call of the game's "is the entity on the ground" for the player in the 0.5 s after such a skill started: when it came after UseSkill, what the game answered, whether the answer was changed (the one change of the window), and the window
    /// state at that call. A skill played in the wrong form shows as a first call that is "window ran out" or "no window", or a change that went to an earlier call than the stage check.
    /// </summary>
    static partial void DevFormCheck(ZEntity entity, bool original, int what, bool airOpen, bool groundOpen, LogicRuntimeBlock block, int opener)
    {
        if (!StarOverlay.Ingame.Ui.StickerCache.DevLogActive || _formUseId <= 0) return;
        try
        {
            var now = Time.realtimeSinceStartup;
            if (now - _formUseAt > 0.5f || !IsPlayer(entity)) return;
            var changed = what == CheckChanged;
            var windows = (airOpen ? "air-window open " : "") + (groundOpen ? "ground-window open" : "");
            var window = what switch
            {
                CheckNoWindow => "no window",
                CheckRanOut => "window ran out",
                CheckNoChange => windows + " (the answer did not need a change)",
                CheckOtherBlock => windows + " (ignored: the check is of the stage group " + (block?.BlockData?.LogicDataId ?? 0) + ", not of skill " + opener + ")",
                _ => windows,
            };
            _formChecks++;
            if (changed) _formChanged++;
            FormLog($"form: t {now:0.000} +{(now - _formUseAt) * 1000f:0} ms after UseSkill {_formUseId}: the player's on-the-ground check #{_formChecks}: game said {original}, answered {(changed ? !original : original)}{(changed ? " (CHANGED)" : "")}; {(window.Length > 0 ? window : "-")}; {HeldSkillRepeater.PlayState()}");
        }
        catch (Exception)
        {
        }
    }

    static partial void DevStageOnGround(bool toAir)
    {
        if (HeldSkillRepeater.DevOff) return;
        HeldSkillRepeater.PlayLog($"play: the stage condition 'on the ground' was answered {(toAir ? "no" : "yes")} for the player (땅/공중 형태 flipped the game's answer)");
    }

    /// <summary>A skill of the lists is fired: the play log is open for 1.5 s.</summary>
    static partial void DevAirFire() => HeldSkillRepeater.OpenPlayWindow(1.5f);

    static partial void DevCounterFollowUpOff()
    {
        if (HeldSkillRepeater.DevOff) return;
        HeldSkillRepeater.PlayLog($"play: 후속 끄기: next stage 3 -> -1; {HeldSkillRepeater.PlayState()}");
    }
}
#endif
