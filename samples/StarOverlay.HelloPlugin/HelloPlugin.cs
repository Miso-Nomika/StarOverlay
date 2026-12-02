using StarOverlay.Framework;

namespace StarOverlay.HelloPlugin;

/// <summary>가장 작은 플러그인 예제: 창에 글 한 줄, 설정 토글 하나, 게임 Lua 실행 버튼 하나.</summary>
public sealed class HelloPlugin : IPlugin
{
    // 첫 값이 플러그인 ID(넣는 폴더 이름과 같게), 둘째가 게임에 보이는 이름
    public PluginInfo Info { get; } = new("hello.sample", "예제", "1.0.0");

    private volatile string _lua = "아직 실행 안 함";

    public void Load(IPluginContext context)
    {
        // 설정 창에 토글 하나. 값은 context.Settings에 "true"/"false" 글자로 저장됨
        context.Controls.AddToggle("show-time", "시각 표시", true);

        // 설정 창에 버튼 하나: 게임 Lua를 실행하고 결과를 창에 보여 줌 (실패해도 예외 없이 Ok=false와 이유가 옴)
        context.Controls.AddButton("lua-test", "Lua 실행 (return 1+1)", async () =>
        {
            _lua = "실행 중…";
            var result = await context.Game.RunLua("return 1+1");
            _lua = (result.Ok ? "성공: " : "실패: ") + result.Result;
        });

        // 창에 글. 함수는 화면을 그릴 때마다 불리므로 늘 최신 값이 보임
        context.Ui.AddLabel("hello", "예제", () =>
            context.Settings.Get("show-time") != "false" ? DateTime.Now.ToString("HH:mm:ss") : "안녕하세요");
        context.Ui.AddLabel("lua", "Lua", () => _lua);
    }

    public void Unload()
    {
        // 정리할 것이 없음. 이벤트를 구독했다면 여기서 해제
    }
}
