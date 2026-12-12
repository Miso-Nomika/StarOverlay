using System.Globalization;
using StarOverlay.Framework;

namespace StarOverlay.RepeatInput;

/// <summary>
/// "연속 입력": the window lists the skills the player has used, each with its picture and "켜짐"/"꺼짐"; pressing a row switches the skill on or off,
/// the "✕" of a row deletes it. A skill that is on keeps firing while its key is held (the in-game agent repeats the game's own "use this skill"
/// call; this plugin only keeps the choice). The settings window (⚙) holds the repeat interval and the pre-input (its switch and how long it tries), and its "편집" tab the conditional rules
/// ("조건부 발동"): by a skill (a press of a skill goes out as another one while that one can be used) and by a buff (the same while the own character has the buff). They work whenever this plugin is on.
/// </summary>
public sealed class SkillRepeatPlugin : IPlugin
{
    private const int PollMs = 300;
    private const string IntervalKey = "interval";
    private const string EarlyKey = "early";
    private const string EarlyMsKey = "early-ms";
    private const int IntervalStep = 25;

    private IPluginContext? _context;
    private RepeatModel? _model;
    private RuleModel? _rules;
    private BuffRuleModel? _buffRules;
    private Timer? _poll;
    private readonly object _gate = new(); // the timer tick and Unload: once unloaded, a tick no longer writes the skills and the rules back
    private volatile bool _stopped;
    private Action? _specChanged;

    public PluginInfo Info { get; } = new("skill.repeat", "연속 입력", "0.4.15");

    public void Load(IPluginContext context)
    {
        _context = context;
        var library = Path.Combine(context.PluginDirectory, "assets", "library");
        // the skills, their forms and the two kinds of rules are kept per spec ("자동 프리셋"); the rest of the settings are common
        var presets = new SpecPresets(context.Settings, RepeatModel.OnKey, RepeatModel.SeenKey, RepeatModel.ShownKey, RuleModel.SettingKey, BuffRuleModel.SettingKey);
        RuleModel.MoveOld(key => context.Settings.Get(key), (key, value) => context.Settings.Set(key, value),
            () => JsonPluginSettings.Open(context.GameDirectory, "target.assist").Get(RuleModel.OldKey)); // the rules kept by "전투 개선" before they moved here (taken once)
        presets.Refresh();
        var model = _model = new RepeatModel(presets.Read, presets.Write, library);
        // the skill choices of both kinds of rules come from the list above (per spec, kept over a restart): one source for the three
        var rules = _rules = new RuleModel(presets.Read, presets.Write, model.UsedForms);
        var buffRules = _buffRules = new BuffRuleModel(presets.Read, presets.Write, model.UsedForms, () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        _specChanged = () =>
        {
            lock (_gate)
            {
                if (_stopped) return;
                presets.Refresh();
                model.SpecChanged();
                Push(); // the new spec's skills and rules reach the agent now
            }
        };
        PlayerSpec.Changed += _specChanged;
        context.Ui.SetDefaultSize(0.1492708, 0.2338889);
        context.Controls.UseFrameButton(0, "⚙️", opensSettings: true);
        context.Controls.AddGroup("group-spec", "자동 프리셋");
        context.Controls.AddButton("spec-now", "현재 프리셋", () => { }); // read-only: the button only shows the spec the skills and rules are kept for
        context.Controls.ButtonText("spec-now", () => PlayerSpec.Current.Length > 0 ? PlayerSpec.Current : "확인 전");
        context.Controls.Hint("spec-now", "세부직업을 바꾸면 자동으로 바뀝니다");
        context.Controls.AddGroup("group-repeat", "반복 입력");
        context.Controls.AddText(IntervalKey, "반복 간격(ms, 50~500, 25씩)", SkillRepeat.DefaultInterval.ToString(CultureInfo.InvariantCulture), SkillRepeat.MinInterval, SkillRepeat.MaxInterval, IntervalStep);
        context.Controls.Hint(IntervalKey, "꾹 누르는 동안 이 간격마다 스킬을 다시 입력합니다");
        context.Controls.AddGroup("group-early", "선입력");
        context.Controls.AddToggle(EarlyKey, "선입력", true);
        context.Controls.Hint(EarlyKey, "게임이 받지 않은 반복 입력을 간격을 기다리지 않고 다음 프레임에 바로 다시 시도합니다");
        context.Controls.AddText(EarlyMsKey, "선입력 유지(ms, 50~500, 50씩)", SkillRepeat.DefaultEarlyMs.ToString(CultureInfo.InvariantCulture), SkillRepeat.MinEarlyMs, SkillRepeat.MaxEarlyMs, SkillRepeat.EarlyStepMs);
        context.Controls.Hint(EarlyMsKey, "반복 입력이 들어갈 때마다 이 시간 동안 매 프레임 다시 시도합니다. 반복 간격 이상이면 꾹 누르는 동안 계속 시도합니다");
        context.Controls.ShowWhen(EarlyMsKey, EarlyKey);
        context.Ui.AddLabel("skill.repeat.hint", "연속 입력", Hint);
        context.Ui.AddIcons("skill.repeat.skills", model.Rows, () => 36, () => true, model.Toggle, model.Remove);
        // two editors, each with its own candidates and number input: skills in one, buffs in the other (the buttons above the list switch between them)
        context.Ui.AddEditor("skill.repeat.rules", "스킬 조건 발동", rules.Rows, rules.Candidates, rules.Apply, "발동할 스킬을 고르세요", "스킬을 한 번 사용하면 여기에 나타납니다", "스킬 ID 입력");
        context.Ui.AddEditor("skill.repeat.buff-rules", "버프 조건 발동", buffRules.Rows, buffRules.Candidates, buffRules.Apply, "조건이 될 버프를 고르세요", "최근 1분 안에 걸린 내 버프가 없습니다", "버프 ID 입력");
        context.Ui.HintEditor("skill.repeat.rules", "위에 있을수록 먼저 적용됩니다");
        context.Ui.HintEditor("skill.repeat.buff-rules", "위에 있을수록 먼저 적용됩니다");
        SkillRepeat.SetActive(true);
        Push();
        _poll = new Timer(_ => Tick(), null, PollMs, PollMs); // a skill just used, a switch or a new interval reaches the agent within a third of a second
    }

    public void Unload()
    {
        if (_specChanged != null) PlayerSpec.Changed -= _specChanged;
        _specChanged = null;
        lock (_gate) _stopped = true; // waits for a running tick (one Push, short); a later tick writes nothing (the lock is re-entrant, so an Unload from inside a tick does not stall)
        _poll?.Dispose();
        _poll = null;
        SkillRepeat.SetActive(false); // the agent lets go of the game once no instance of the plugin is left
        if (!SkillRepeat.Active)
        {
            SkillRepeat.Set([], Interval()); // the skills and the rules go with the last one (a newer instance keeps them)
            SkillRepeat.SetRules([], []);
        }
    }

    private void Tick()
    {
        lock (_gate)
        {
            if (!_stopped) Push();
        }
    }

    private void Push()
    {
        if (_model == null) return;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _model.Observe(RecentSkills.Recent(now, long.MaxValue).OrderBy(pair => pair.Seen).Select(pair => (pair.Skill, pair.Seen)));
        _buffRules?.Observe(LiveCombat.Rows.FirstOrDefault(f => f.Self)?.Buffs ?? []);
        SkillRepeat.SetRules(_rules?.Active(), _buffRules?.Active());
        SkillRepeat.Set(_model.OnIds(), Interval(), _context?.Settings.Get(EarlyKey) != "false", EarlyMs()); // all forms of a switched-on skill
    }

    private int EarlyMs() =>
        int.TryParse(_context?.Settings.Get(EarlyMsKey), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? Math.Clamp(value, SkillRepeat.MinEarlyMs, SkillRepeat.MaxEarlyMs)
            : SkillRepeat.DefaultEarlyMs;

    private int Interval() =>
        int.TryParse(_context?.Settings.Get(IntervalKey), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? Math.Clamp(value, SkillRepeat.MinInterval, SkillRepeat.MaxInterval)
            : SkillRepeat.DefaultInterval;

    private string Hint() => _model?.Seen().Count > 0 ? "" : "<color=#9ea9bb>스킬을 한 번 사용하면 아래에 나타납니다</color>";
}
