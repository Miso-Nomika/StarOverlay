using System.Globalization;
using StarOverlay.Framework;

namespace StarOverlay.CombatAssist;

/// <summary>
/// "전투 개선": with the centre correction on, the game targets the enemy nearest to the middle of the screen (it is left for another one only when that one is nearer to the
/// centre by more than the margin). The in-game agent does it with the game's own target calls and reports the enemies it sees; this plugin shows them in its window (the enemy
/// the game targets now, the one nearest to the centre, the others in that order) and keeps the options of the settings window (the gear button): how far an enemy may be,
/// the centre correction and its margin, and what the list shows. Its settings window also holds the editor of the skills played in a fixed form, sky or ground, whatever the player stands on ("땅/공중 형태").
/// (The conditional rules, "조건부 발동", moved to the plugin "연속 입력", which takes over the rules kept here once.)
/// </summary>
public sealed class TargetAssistPlugin : IPlugin
{
    private const string DetectSetting = "detect-distance";
    private const string ReleaseDistSetting = "release-distance";
    private const string ListSetting = "show-list";
    private const string OffscreenSetting = "show-offscreen";
    private const string BlockSetting = "block-height";
    private const string CenterSetting = "center-fix";
    private const string HoldSetting = "hold-ms";
    private const string AimHeightSetting = "aim-height";
    private const string ShowAimSetting = "show-aim";
    private const string AreaSetting = "area-select";
    private const string AcquireSetting = "acquire-px";
    private const string ReleaseSetting = "release-px";
    private const string CirclesSetting = "show-circles";
    private const string ManualSetting = "manual-aim";
    private const string BlockAutoSetting = "block-game-auto";
    private const string KillSetting = "switch-on-kill";
    private const string MarginSetting = "switch-margin";
    private const string CounterSetting = "no-counter-follow-up";
    private const int PollMs = 1000;
    private const int MaxLines = 12;

    private IPluginContext? _context;
    private Timer? _poll;
    private readonly object _gate = new(); // the timer tick and Unload: once unloaded, a tick no longer writes the options back
    private volatile bool _stopped;
    private AirSkillModel? _air;
    private Action? _specChanged;

    public PluginInfo Info { get; } = new("target.assist", "전투 개선 <dev>", "0.4.15");

    public void Load(IPluginContext context)
    {
        _context = context;
        MoveOldSettings(context);
        var presets = new SpecPresets(context.Settings, AirSkillModel.SettingKey); // the ground/sky forms are kept per spec ("자동 프리셋"); the rest of the settings are common
        presets.Refresh();
        _air = new AirSkillModel(presets.Read, presets.Write);
        _specChanged = () =>
        {
            lock (_gate)
            {
                if (_stopped) return;
                presets.Refresh();
                Push(); // the new spec's forms reach the agent now
            }
        };
        PlayerSpec.Changed += _specChanged;
        context.Ui.SetDefaultSize(0.17375, 0.1385185);
        context.Controls.UseFrameButton(0, "⚙️", opensSettings: true);
        context.Controls.AddGroup("group-spec", "자동 프리셋");
        context.Controls.AddButton("spec-now", "현재 프리셋", () => { }); // read-only: the button only shows the spec the forms are kept for
        context.Controls.ButtonText("spec-now", () => PlayerSpec.Current.Length > 0 ? PlayerSpec.Current : "확인 전");
        context.Controls.Hint("spec-now", "세부직업을 바꾸면 자동으로 바뀝니다");
        context.Controls.AddGroup("group-area", "목표 선택");
        context.Controls.AddToggle(AreaSetting, "영역 선택", false);
        context.Controls.AddGroup("group-range", "범위 설정");
        context.Controls.AddText(AimHeightSetting, "기준점 높이(위로 %, 0~50)", TargetAssist.DefaultAimHeight.ToString(CultureInfo.InvariantCulture), TargetAssist.MinAimHeight, TargetAssist.MaxAimHeight, TargetAssist.AimHeightStep);
        context.Controls.AddText(AcquireSetting, "탐지 반지름(px, 50~500)", TargetAssist.DefaultAcquirePx.ToString(CultureInfo.InvariantCulture), TargetAssist.MinAcquirePx, TargetAssist.MaxAcquirePx, TargetAssist.AreaStepPx);
        context.Controls.AddText(ReleaseSetting, "해제 반지름(px, 100~800)", TargetAssist.DefaultReleasePx.ToString(CultureInfo.InvariantCulture), TargetAssist.MinReleasePx, TargetAssist.MaxReleasePx, TargetAssist.AreaStepPx);
        context.Controls.AddText(DetectSetting, "탐지 거리(m, 7~35, 2씩)", TargetAssist.DefaultDetectDistance.ToString(CultureInfo.InvariantCulture), TargetAssist.MinDetectDistance, TargetAssist.MaxDetectDistance, TargetAssist.DistanceStep);
        context.Controls.AddText(ReleaseDistSetting, "해제 거리(m, 14~42, 2씩)", TargetAssist.DefaultReleaseDistance.ToString(CultureInfo.InvariantCulture), TargetAssist.MinReleaseDistance, TargetAssist.MaxReleaseDistance, TargetAssist.DistanceStep);
        context.Controls.AddToggle(ShowAimSetting, "기준점 표시(빨간 십자)", false);
        context.Controls.AddToggle(CirclesSetting, "반지름 표시(초록 탐지·주황 해제)", false);
        context.Controls.AddGroup("group-switch", "목표 전환");
        context.Controls.AddText(HoldSetting, "공격 중 유지(ms, 500~5000)", TargetAssist.DefaultHoldMs.ToString(CultureInfo.InvariantCulture), TargetAssist.MinHoldMs, TargetAssist.MaxHoldMs, TargetAssist.HoldStepMs);
        context.Controls.AddToggle(CenterSetting, "중앙 보정", false);
        context.Controls.AddText(MarginSetting, "전환 여유(px, 10~60)", TargetAssist.DefaultSwitchMargin.ToString(CultureInfo.InvariantCulture), TargetAssist.MinSwitchMargin, TargetAssist.MaxSwitchMargin, TargetAssist.SwitchMarginStep);
        context.Controls.AddToggle(KillSetting, "처치 시 즉시 전환", false);
        context.Controls.AddToggle(ManualSetting, "고정/변경 시 기준점 사용", false);
        context.Controls.AddToggle(BlockAutoSetting, "게임 자동 목표 끄기", false);
        context.Controls.AddGroup("group-list", "주변 적 목록");
        context.Controls.AddToggle(ListSetting, "목록 표시", true);
        context.Controls.AddText(BlockSetting, "적 한 명 높이(px, 30~100, 2씩)", DefaultBlockHeight.ToString(CultureInfo.InvariantCulture), MinBlockHeight, MaxBlockHeight, BlockStep);
        context.Controls.AddToggle(OffscreenSetting, "화면 밖 적 포함", true);
        context.Controls.AddGroup("group-skill", "스킬 동작");
        context.Controls.AddToggle(CounterSetting, "공중 반격 후속 끄기", false);
        // everything but the list of the enemies around depends on the area selection; a setting is shown only while the toggle it depends on is on (and that toggle is shown); the settings window sets a
        // setting in by the length of this chain and draws a line down its left side for each step
        context.Controls.ShowWhen("group-range", AreaSetting);
        context.Controls.ShowWhen("group-switch", AreaSetting);
        context.Controls.ShowWhen(AimHeightSetting, AreaSetting);
        context.Controls.ShowWhen(ShowAimSetting, AreaSetting);
        context.Controls.ShowWhen(AcquireSetting, AreaSetting);
        context.Controls.ShowWhen(ReleaseSetting, AreaSetting);
        context.Controls.ShowWhen(CirclesSetting, AreaSetting);
        context.Controls.ShowWhen(DetectSetting, AreaSetting);
        context.Controls.ShowWhen(ReleaseDistSetting, AreaSetting);
        context.Controls.ShowWhen(HoldSetting, AreaSetting); // it holds the target for the release by the areas as well as for the centre correction
        context.Controls.ShowWhen(CenterSetting, AreaSetting);
        context.Controls.ShowWhen(KillSetting, AreaSetting);
        context.Controls.ShowWhen(ManualSetting, AreaSetting);
        context.Controls.ShowWhen(BlockAutoSetting, AreaSetting);
        context.Controls.ShowWhen(MarginSetting, CenterSetting);
        context.Controls.ShowWhen(BlockSetting, ListSetting);
        context.Controls.ShowWhen(OffscreenSetting, ListSetting);
        // short grey lines under the settings whose name is not enough
        context.Controls.Hint(AreaSetting, "기준점 주변의 적을 자동으로 고정합니다. 끄면 아래 기능이 모두 꺼집니다");
        context.Controls.Hint(DetectSetting, "이 거리 안의 적만 새로 잡습니다");
        context.Controls.Hint(ReleaseDistSetting, "잡은 목표를 이 거리까지 유지합니다(보스는 조금 더 멀리까지)");
        context.Controls.Hint(HoldSetting, "공격 중과 공격 직후에는 목표를 풀거나 바꾸지 않습니다");
        context.Controls.Hint(CenterSetting, "기준점에 더 가까운 적이 생기면 그 적으로 바꿉니다");
        context.Controls.Hint(MarginSetting, "현재 목표보다 이만큼 더 가까워야 바꿉니다");
        context.Controls.Hint(KillSetting, "죽으면 해제 반지름 안에서 기준점에 가장 가까운 적을 바로 고정합니다");
        context.Controls.Hint(ManualSetting, "고정/변경 입력 시 기준점에 가까운 적을 고정합니다");
        context.Controls.Hint(BlockAutoSetting, "게임이 스스로 목표를 고르는 동작을 막습니다");
        context.Controls.Hint(CounterSetting, "공중 반격이 대상을 친 뒤 뒤로 날아오르는 후속 동작 없이 끝납니다.");
        context.Ui.AddEditor("target.assist.air", "땅/공중 형태", _air.Rows, _air.Candidates, _air.Apply, "최근 사용한 스킬 (땅·공중 형태가 있는 스킬 선택)", "스킬을 한 번 사용하면 여기에 나타납니다", "스킬 ID 입력");
        context.Ui.AddList("target.assist.list", Rows, "", BlockHeight);
        TargetAssist.SetActive(true);
        Push();
        _poll = new Timer(_ => Tick(), null, PollMs, PollMs); // an option changed in the settings window reaches the agent within a second
    }

    public void Unload()
    {
        if (_specChanged != null) PlayerSpec.Changed -= _specChanged;
        _specChanged = null;
        lock (_gate) _stopped = true; // waits for a running tick (one Push, short); a later tick writes nothing (the lock is re-entrant, so an Unload from inside a tick does not stall)
        _poll?.Dispose();
        _poll = null;
        TargetAssist.SetActive(false); // the agent lets go of the game once no instance of the plugin is left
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
        var settings = _context?.Settings;
        if (settings == null) return;
        TargetAssist.SetSkillForms(_air?.SkyIds(), _air?.GroundIds(), _air?.HeightIds());
        TargetAssist.SetNoCounterFollowUp(settings.Get(CounterSetting) == "true");
        var detect = int.TryParse(settings.Get(DetectSetting), NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) ? d : TargetAssist.DefaultDetectDistance;
        var releaseDistance = int.TryParse(settings.Get(ReleaseDistSetting), NumberStyles.Integer, CultureInfo.InvariantCulture, out var r) ? r : TargetAssist.DefaultReleaseDistance;
        TargetAssist.SetOptions(detect, releaseDistance, settings.Get(ListSetting) != "false", settings.Get(OffscreenSetting) != "false",
            centerFix: settings.Get(CenterSetting) == "true",
            switchMargin: int.TryParse(settings.Get(MarginSetting), NumberStyles.Integer, CultureInfo.InvariantCulture, out var margin) ? margin : TargetAssist.DefaultSwitchMargin,
            switchOnKill: settings.Get(KillSetting) == "true",
            holdMs: int.TryParse(settings.Get(HoldSetting), NumberStyles.Integer, CultureInfo.InvariantCulture, out var hold) ? hold : TargetAssist.DefaultHoldMs,
            aimHeight: int.TryParse(settings.Get(AimHeightSetting), NumberStyles.Integer, CultureInfo.InvariantCulture, out var aim) ? aim : TargetAssist.DefaultAimHeight,
            showAim: settings.Get(ShowAimSetting) == "true",
            areaSelect: settings.Get(AreaSetting) == "true",
            acquirePx: int.TryParse(settings.Get(AcquireSetting), NumberStyles.Integer, CultureInfo.InvariantCulture, out var acquire) ? acquire : TargetAssist.DefaultAcquirePx,
            releasePx: int.TryParse(settings.Get(ReleaseSetting), NumberStyles.Integer, CultureInfo.InvariantCulture, out var release) ? release : TargetAssist.DefaultReleasePx,
            showCircles: settings.Get(CirclesSetting) == "true",
            manualAim: settings.Get(ManualSetting) == "true",
            blockGameAuto: settings.Get(BlockAutoSetting) == "true");
    }

    /// <summary>
    /// The fixed forms were kept in the settings of the plugin "연속 입력" before they moved here: the first time, they are taken over from there (once; nothing is taken when this plugin has its own).
    /// </summary>
    private static void MoveOldSettings(IPluginContext context)
    {
        try
        {
            var old = JsonPluginSettings.Open(context.GameDirectory, "skill.repeat");
            foreach (var key in new[] { AirSkillModel.SettingKey, "hop-skills" })
            {
                var value = old.Get(key);
                if (!string.IsNullOrWhiteSpace(value) && string.IsNullOrWhiteSpace(context.Settings.Get(key))) context.Settings.Set(key, value);
            }
        }
        catch (Exception)
        {
        }
    }

    private const int MinBlockHeight = 30;
    private const int MaxBlockHeight = 100;
    private const int BlockStep = 2;
    private const int DefaultBlockHeight = 44;      // the height of one enemy in the list: a health row and a thin toughness line, or one health row
    private const double ToughnessShare = 10.0 / 44; // the toughness line (with the gap under it) takes this share of the height of an enemy
    private const int StripeGap = 4;                   // the space under the last row of an enemy
    // the bars (dim enough for white letters) and the stripes at the left edge (bright, so that the kind is seen even when the health bar is short)
    private const int HealthColor = 0x2B8F59, HealthStripe = 0x49C27F;   // a monster
    private const int EliteColor = 0x8B5CC4, EliteStripe = 0xB07CF0;     // an elite
    private const int BossColor = 0xC8433A, BossStripe = 0xFF5A4E;       // a boss
    private const int TargetColor = 0xB8862B, TargetStripe = 0xFFD15C;   // the one the game targets now
    private const int OffscreenTextColor = 0x9AA3B2;
    private const int ToughnessColor = 0xC9D3E0;       // the toughness line: light grey-blue
    private const int BackColor = 0x0E1218, TargetBack = 0x2A2210; // behind the bars: dark, so that the letters read on any map

    private IReadOnlyList<MeterRowView> Rows() => TargetAssist.ShowList ? Format(TargetAssist.Candidates, TargetAssist.ShowOffscreen, BlockHeight()) : [];

    /// <summary>The height of one enemy in the list (the setting "적 한 명 높이").</summary>
    private int BlockHeight() =>
        int.TryParse(_context?.Settings.Get(BlockSetting), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? Math.Clamp(value, MinBlockHeight, MaxBlockHeight) : DefaultBlockHeight;

    /// <summary>One row per enemy, with a thin toughness line under it while the enemy has a toughness (every enemy takes <paramref name="blockHeight"/>; one health row takes all of it without
    /// toughness). The row has a bar of the kind's colour (a monster green, an elite purple, a boss red, the target gold) and a stripe of the same kind at its left edge, the name with the level and
    /// the distance dimmer after it, and at the right end the health left in bold with its percent, then the toughness left; enemies off the screen are dimmer.</summary>
    internal static IReadOnlyList<MeterRowView> Format(IReadOnlyList<TargetCandidate> candidates, bool showOffscreen, int blockHeight = DefaultBlockHeight)
    {
        var rows = new List<MeterRowView>();
        var thin = (int)Math.Round(blockHeight * ToughnessShare); // the toughness line with its gap
        var full = blockHeight - thin;                            // the health row above it
        foreach (var enemy in candidates.Where(c => c.OnScreen || showOffscreen).Take(MaxLines))
        {
            var bar = enemy.Current ? TargetColor : enemy.Kind == 2 ? BossColor : enemy.Kind == 1 ? EliteColor : HealthColor;
            var stripe = enemy.Current ? TargetStripe : enemy.Kind == 2 ? BossStripe : enemy.Kind == 1 ? EliteStripe : HealthStripe;
            var back = enemy.Current ? TargetBack : BackColor;
            var backOpacity = enemy.Current ? 70 : 55;
            var fillOpacity = enemy.OnScreen ? 70 : 35;
            var name = Plain(enemy.Name);
            if (enemy.Current) name = "<b>" + name + "</b>";
            var detail = (enemy.Level > 0 ? "Lv" + enemy.Level + " · " : "") + enemy.Meters.ToString("0.#", CultureInfo.InvariantCulture) + "m";
            name += " <size=85%><alpha=#99>" + detail + "<alpha=#FF></size>";
            // "145,548(60%)·34,623(86%)": the health left and, while the enemy has a toughness, the toughness left, each with its percent
            var health = enemy.MaxHp > 0 ? Left(enemy.Hp, enemy.MaxHp, true) : "-";
            if (enemy.MaxBreak > 0) health += "<alpha=#80>·<alpha=#CC>" + Left(enemy.Break, enemy.MaxBreak, false) + "<alpha=#FF>";
            var hasLine = enemy.MaxBreak > 0;
            var percent = enemy.MaxHp > 0 ? Math.Clamp(enemy.Hp * 100.0 / enemy.MaxHp, 0, 100) : 0; // a percent: the window draws the fill from it
            rows.Add(new MeterRowView("", name, -1, health, percent, false, bar, [], TextColor: enemy.OnScreen ? 0 : OffscreenTextColor, Height: hasLine ? full : blockHeight,
                BackColor: back, BackOpacity: backOpacity, FillOpacity: fillOpacity, StripeColor: stripe, Gap: hasLine ? 0 : StripeGap, RichName: true));
            if (!hasLine) continue;
            // the toughness is a thin line under the health, without text, joined to the health row (no gap) and to its stripe
            rows.Add(new MeterRowView("", "", -1, "", Math.Clamp(enemy.Break * 100.0 / enemy.MaxBreak, 0, 100), false, ToughnessColor, [], Height: thin,
                BackColor: back, BackOpacity: backOpacity, FillOpacity: 85, StripeColor: stripe, Gap: StripeGap));
        }

        return rows;
    }

    /// <summary>"145,548(60%)": the number (bold when asked) and, smaller and dimmer, the percent.</summary>
    private static string Left(long now, long max, bool bold)
    {
        var number = now.ToString("N0", CultureInfo.InvariantCulture);
        return (bold ? "<b>" + number + "</b>" : number) + "<size=80%><alpha=#B3>(" + (now * 100 / max).ToString(CultureInfo.InvariantCulture) + "%)<alpha=#FF></size>";
    }

    private static string Plain(string text) => text.Replace('<', '‹').Replace('>', '›');
}
