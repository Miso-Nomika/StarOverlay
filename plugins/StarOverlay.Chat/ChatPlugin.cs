using StarOverlay.Framework;

namespace StarOverlay.Chat;

public sealed class ChatPlugin : IPlugin
{
    public PluginInfo Info { get; } = new("chat", "채팅", "0.4.16");

    public void Load(IPluginContext context)
    {
        ChatGloss.Attach();
        TranslationPrompt.Apply(context.Settings.Get("translate-prompt"));
        TranslationDevice.Apply(context.Settings.Get("translate-device"));
        var model = context.Settings.Get("translate-model");
        if (CloudTranslation.Upgrade(model) is { } upgraded && upgraded != model) context.Settings.Set("translate-model", upgraded); // the stored "Claude" / "Gemini Flash" of an earlier build: shown and matched as the current choice
        TranslationModel.Apply(model);
        CloudTranslation.Claude.Apply(SecretStore.Unprotect(context.Settings.Get("claude-key")));
        CloudTranslation.Gemini.Apply(SecretStore.Unprotect(context.Settings.Get("gemini-key")));
        ChatGloss.SetIme(Flag(context, "show-ime"));
        ChatGloss.SetTranslation(Flag(context, "show-translation"));
        context.Controls.UseFrameButton(0, "\u2699\uFE0F", opensSettings: true);
        context.Controls.UsePromptButton(1, "\U0001F4DD");
        context.Controls.AddGroup("group-show", "표시");
        context.Controls.AddToggle("show-system", "시스템 메시지", true); // first: loot and notices in the chat
        context.Controls.AddToggle("show-ime", "IME 표시", true, ChatGloss.SetIme);
        context.Controls.AddText("text-size", "채팅 크기", "9", 9, 32);
        context.Controls.AddText("line-gap", "줄 간격", "0", 0, 24);
        context.Controls.AddToggle("always-show", "항상 표시", false); // read by the in-game agent from the snapshot (UiRoot.SetVisible)
        context.Controls.AddGroup("group-translate", "번역");
        context.Controls.AddToggle("show-translation", "번역문 표시", true, ChatGloss.SetTranslation);
        context.Controls.AddText("translate-model", "번역 모델", "");
        context.Controls.ChoiceLabels("translate-model", CloudTranslation.Label); // ChatGPT shows its model; the stored value stays "ChatGPT"
        context.Controls.Status("translate-model", () => new SettingStatus(CloudTranslation.Describe(TranslationModel.ChosenModel()), "")); // a grey line for the picked one
        context.Controls.AddText("translate-device", "연산", TranslationDevice.Cpu);
        context.Controls.AddButton("translate-download", "번역 도구 받기", TranslationModel.StartDownload);
        context.Controls.AddButton("translate-delete", "번역 모델 삭제", TranslationModel.DeleteInUse);
        // a cloud translator instead of a model on this PC: no download or delete, but its API key (stored encrypted) and "등록", or the ChatGPT sign-in
        var cloud = CloudTranslation.All.Select(backend => backend.Choice).ToList();
        context.Controls.ShowWhen("translate-download", "translate-model", cloud, equal: false);
        context.Controls.ShowWhen("translate-delete", "translate-model", cloud, equal: false);
        context.Controls.ShowWhen("translate-device", "translate-model", cloud, equal: false); // CPU / GPU is for a model on this PC only
        foreach (var (key, backend) in new[] { ("claude-key", CloudTranslation.Claude), ("gemini-key", CloudTranslation.Gemini) })
        {
            var settingKey = key;
            context.Controls.AddSecret(settingKey, "API 키", backend.Apply, () => backend.PressKey(() => context.Settings.Set(settingKey, ""))); // "등록" / "등록해제"
            context.Controls.ButtonText(settingKey, backend.ButtonText);
            context.Controls.ShowWhen(settingKey, "translate-model", backend.Choice);
            context.Controls.Status(settingKey, backend.Status);
        }

        var chatGpt = CloudTranslation.ChatGpt;
        context.Controls.AddButton("chatgpt-sign-in", "ChatGPT 계정", chatGpt.Press);
        context.Controls.ButtonText("chatgpt-sign-in", chatGpt.ButtonText);
        context.Controls.ShowWhen("chatgpt-sign-in", "translate-model", chatGpt.Choice);
        context.Controls.Status("chatgpt-sign-in", chatGpt.Status);
        context.Controls.AddText("translate-prompt", "번역 프롬프트", TranslationPrompt.Default);
        // the translation settings do nothing while the translation is not shown (the cloud ones also follow the model picked)
        context.Controls.ShowWhen("translate-model", "show-translation");
        context.Controls.ShowWhen("translate-prompt", "show-translation");
        context.Controls.Hint("show-ime", "일본어 채팅 아래에 로마자 읽기를 표시합니다");
        context.Controls.Hint("always-show", "로딩·가방 화면에서도 채팅 창을 보여 줍니다");
        context.Controls.Hint("translate-prompt", "번역 모델에 전달하는 지시문입니다");
        context.Ui.AddChat("chat.lines", () => Lines(context), "채팅 없음", () => TextSize(context), () => LineGap(context));
        context.Ui.SetDefaultSize(0.2917708, 0.2964815); // the size of the final default layout
    }

    private static IReadOnlyList<ChatLineView> Lines(IPluginContext context) =>
        Flag(context, "show-system") ? LiveChat.Lines : LiveChat.Lines.Where(line => line.Channel != "시스템").ToList();

    private static bool Flag(IPluginContext context, string key)
    {
        var text = context.Settings.Get(key);
        return text == null || text == "true";
    }

    private static int LineGap(IPluginContext context)
    {
        var text = context.Settings.Get("line-gap");
        if (!int.TryParse(text, out var value)) value = 0;
        return Math.Clamp(value, 0, 24);
    }

    private static int TextSize(IPluginContext context)
    {
        var text = context.Settings.Get("text-size");
        if (!int.TryParse(text, out var value)) value = 9;
        return Math.Clamp(value, 9, 32);
    }

    public void Unload()
    {
        ChatGloss.Detach(); // the translation model is released with the last chat plugin
    }
}
