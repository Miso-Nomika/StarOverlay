using System.Globalization;
using StarOverlay.Framework;

namespace StarOverlay.BuffTracker;

/// <summary>
/// Shows the stacks and the remaining time of buffs the user picked (by uid) as round icons with a ring gauge.
/// The window only shows the icons; adding, changing and deleting is done in the "편집" tab of its settings window.
/// </summary>
public sealed class BuffTrackerPlugin : IPlugin
{
    const int SampleMs = 500;
    const string HideGameBuffsKey = "hide-game-buffs"; // on (default): the game's own buff bar is hidden while the tracker runs

    TrackerModel? _model;
    Timer? _sampler;
    readonly object _gate = new(); // the sampler and Unload: once unloaded, a sample no longer writes
    volatile bool _stopped;
    SpecPresets? _presets;
    Action? _specChanged;

    public PluginInfo Info { get; } = new("buff.tracker", "버프 트래커", "0.4.13");

    public void Load(IPluginContext context)
    {
        var folder = Path.Combine(context.PluginDirectory, "assets", "custom"); // an absolute path: the agent opens the pictures by it
        try
        {
            Directory.CreateDirectory(folder); // the user drops own pictures here
        }
        catch (IOException)
        {
        }

        var presets = _presets = new SpecPresets(context.Settings, TrackerModel.ItemsKey); // the tracked buffs are kept per spec ("자동 프리셋")
        presets.Refresh();
        _specChanged = () =>
        {
            lock (_gate)
            {
                if (!_stopped) presets.Refresh(); // the model reads the list again from the new key at its next look
            }
        };
        PlayerSpec.Changed += _specChanged;
        var model = _model = new TrackerModel(() => presets.Read(TrackerModel.ItemsKey), json => presets.Write(TrackerModel.ItemsKey, json), folder, () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
        {
            PresentOpacity = () => Number(context, "present-opacity", 100),
            AbsentOpacity = () => Number(context, "absent-opacity", 40),
            TimeOpacity = () => Number(context, "time-opacity", 100),
            StacksOpacity = () => Number(context, "stacks-opacity", 100),
        };
        context.Controls.UseFrameButton(0, "⚙️", opensSettings: true);
        context.Controls.AddGroup("group-spec", "자동 프리셋");
        context.Controls.AddButton("spec-now", "현재 프리셋", () => { }); // read-only: the button only shows the spec the tracked buffs are kept for
        context.Controls.ButtonText("spec-now", () => PlayerSpec.Current.Length > 0 ? PlayerSpec.Current : "확인 전");
        context.Controls.Hint("spec-now", "세부직업을 바꾸면 자동으로 바뀝니다");
        context.Controls.AddGroup("group-icon", "아이콘");
        context.Controls.AddText("icon-size", "아이콘 크기", "48", 24, 96);
        context.Controls.AddChoice("layout", "배치", ["가로", "세로"], "가로");
        context.Controls.AddGroup("group-opacity", "투명도");
        context.Controls.AddText("present-opacity", "버프가 있을 때 투명도", "100", 0, 100, step: 10);
        context.Controls.AddText("absent-opacity", "버프가 없을 때 투명도", "40", 0, 100, step: 10);
        context.Controls.AddText("time-opacity", "시간 투명도", "100", 0, 100, step: 10);
        context.Controls.AddText("stacks-opacity", "중첩 투명도", "100", 0, 100, step: 10);
        context.Controls.AddGroup("group-game", "게임 UI");
        context.Controls.AddToggle(HideGameBuffsKey, "기존 버프 UI 숨김", true); // read by the agent from the window's settings
        context.Controls.Hint(HideGameBuffsKey, "켜면 이 플러그인이 켜져 있는 동안 게임의 기존 버프 표시를 숨깁니다");
        context.Ui.AddIcons("buff.tracker.icons", () => model.Icons(Own()), () => IconSize(context), () => context.Settings.Get("layout") == "세로");
        context.Ui.AddEditor("buff.tracker.items", "추적 중인 버프", model.Rows, model.Candidates, model.Apply);
        // the first line beside the title, all of it with the "도움말" button
        context.Ui.HintEditor("buff.tracker.items", string.Join("\n",
            "버프 아이콘은 중첩과 남은 시간으로 표시됩니다.",
            "버프 아이콘은 그 버프의 중첩과 남은 시간(링과 시간 숫자)으로 표시됩니다.",
            "",
            "조합: 다른 버프를 고르면 이 버프의 중첩은 그대로 쓰고, 남은 시간은 고른 버프의 것을 씁니다.",
            "  예) 중첩만 있는 버프 + 그 버프의 재사용 대기시간 버프",
            "",
            "바깥링: 조합을 고른 뒤에 고를 수 있습니다. 고른 버프의 남은 시간이 아이콘 바깥쪽 링으로 더해집니다.",
            "  바깥링 버프가 끝나면 중첩이 초기화된 것으로 보고 중첩을 표시하지 않습니다.",
            "",
            "조합이나 바깥링에 쓴 버프는 그 버프 아래에 붙고, 따로 아이콘이 나오지 않습니다. 색만 정할 수 있으며 그 링의 색이 됩니다.",
            "켜기/끄기 버튼(삭제 왼쪽)으로 지우지 않고 잠시 숨길 수 있습니다."));
        _sampler = new Timer(_ =>
        {
            lock (_gate)
            {
                if (!_stopped) model.Observe(Own());
            }
        }, null, 0, SampleMs);
    }

    public void Unload()
    {
        if (_specChanged != null) PlayerSpec.Changed -= _specChanged;
        _specChanged = null;
        lock (_gate) _stopped = true; // waits for a running sample (short); a later one writes nothing (the lock is re-entrant, so an Unload from inside a sample does not stall)
        _sampler?.Dispose();
        _sampler = null;
    }

    static IReadOnlyList<LiveBuff> Own() => LiveCombat.Rows.FirstOrDefault(f => f.Self)?.Buffs ?? [];

    static int Number(IPluginContext context, string key, int fallback) =>
        int.TryParse(context.Settings.Get(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? Math.Clamp(value, 0, 100) : fallback;

    static int IconSize(IPluginContext context)
    {
        return int.TryParse(context.Settings.Get("icon-size"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? Math.Clamp(value, 24, 96) : 48;
    }
}
