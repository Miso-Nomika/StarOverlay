namespace StarOverlay.Framework;

/// <summary>What the last check, sign-in or translation of a cloud translator said.</summary>
public enum CloudState
{
    None,
    Checking,
    Registered,
    KeyError,
    NetworkError,
    RateLimited,
    Failed,
    SignInFailed,
}

/// <summary>
/// One cloud translator of the chat (a choice of the translation model): Claude and Gemini with an API key, ChatGPT with a sign-in. It holds the key (or the
/// signed-in flag) and the result of the last check; the requests themselves are sent by the service. With a cloud translator picked, the local llama-server
/// is not started.
/// </summary>
public sealed class CloudBackend(string choice, string model, bool signIn, string description = "")
{
    string _key = "";
    string _model = model;
    int _state;
    int _signedIn;

    /// <summary>The choice in the translation model list: the stored value, which never changes (the list may show <see cref="Label"/> instead).</summary>
    public string Choice { get; } = choice;

    /// <summary>How the choice reads in the list: ChatGPT shows the model in use once it is known ("ChatGPT (gpt-…-mini)").</summary>
    public string Label() => SignIn && SignedIn && Model.Length > 0 ? $"{Choice} ({Model})" : Choice;

    /// <summary>The grey line under the model choice while this one is picked (ChatGPT adds the model in use once signed in).</summary>
    public string Description() => SignIn && SignedIn && Model.Length > 0 ? description + " 사용 모델: " + Model : description;

    /// <summary>The model asked (ChatGPT: picked from the account's list after the sign-in; "" until then).</summary>
    public string Model
    {
        get => Volatile.Read(ref _model);
        set => Volatile.Write(ref _model, value ?? "");
    }

    /// <summary>True for ChatGPT: a sign-in with the account instead of an API key.</summary>
    public bool SignIn { get; } = signIn;

    public bool Selected => string.Equals(TranslationModel.Selected, Choice, StringComparison.Ordinal);

    /// <summary>The registered API key ("" = none). Never logged.</summary>
    public string Key => Volatile.Read(ref _key);

    /// <summary>For a sign-in: credentials are there (set by the service).</summary>
    public bool SignedIn
    {
        get => Volatile.Read(ref _signedIn) != 0;
        set => Volatile.Write(ref _signedIn, value ? 1 : 0);
    }

    /// <summary>True when lines can be sent: a key that was not refused, or a sign-in.</summary>
    public bool Ready => SignIn ? SignedIn : Key.Length > 0 && Current != CloudState.KeyError;

    public CloudState Current => (CloudState)Volatile.Read(ref _state);

    /// <summary>Raised when the key changed or the account signed in or out (the service drops the lines it waits on).</summary>
    public event Action? KeyChanged;

    /// <summary>Raised when the user pressed "등록" (one tiny request with the key) or the sign-in button.</summary>
    public event Action? CheckRequested;

    /// <summary>Raised when the user pressed "로그아웃".</summary>
    public event Action? SignOutRequested;

    public void Apply(string? key)
    {
        var next = key?.Trim() ?? "";
        if (Interlocked.Exchange(ref _key, next) == next) return;
        Report(CloudState.None);
        KeyChanged?.Invoke();
    }

    /// <summary>The service tells that the credentials changed (signed in or out).</summary>
    public void Changed() => KeyChanged?.Invoke();

    /// <summary>"등록" (or the sign-in button): without a key a key error at once; nothing while no service listens.</summary>
    public void Check()
    {
        if (!SignIn && Key.Length == 0)
        {
            Report(CloudState.KeyError);
            return;
        }

        if (CheckRequested is null) return;
        Report(CloudState.Checking);
        CheckRequested.Invoke();
    }

    /// <summary>The sign-in row's button: signs out when signed in, else starts the sign-in.</summary>
    public void Press()
    {
        if (SignIn && SignedIn) SignOutRequested?.Invoke();
        else Check();
    }

    public void Report(CloudState state) => Volatile.Write(ref _state, (int)state);

    /// <summary>The coloured line under the row; null when there is nothing to say.</summary>
    public SettingStatus? Status() => SignIn ? SignInStatus() : KeyStatus();

    /// <summary>The label of the row's button: for ChatGPT the one OpenAI asks for, or "로그아웃" while signed in; for a key "등록", or "등록해제" once it is registered.</summary>
    public string ButtonText() => SignIn ? (SignedIn ? "로그아웃" : "Continue with ChatGPT") : Current == CloudState.Registered ? "등록해제" : "등록";

    /// <summary>
    /// The key row's button: "등록" checks the key; "등록해제" (once registered) forgets it: <paramref name="removeStored"/> deletes the stored encrypted value,
    /// the key and the status are cleared and no more lines are sent.
    /// </summary>
    public void PressKey(Action removeStored)
    {
        if (Current != CloudState.Registered)
        {
            Check();
            return;
        }

        removeStored();
        Apply("");
        Report(CloudState.None);
    }

    SettingStatus? KeyStatus() => Current switch
    {
        CloudState.Checking => new("확인 중", CloudTranslation.Grey),
        CloudState.Registered => new("등록됨", CloudTranslation.Green),
        CloudState.KeyError => new("키 오류", CloudTranslation.Red),
        CloudState.NetworkError => new("연결 실패", CloudTranslation.Orange),
        CloudState.RateLimited => new("요청 한도 초과", CloudTranslation.Orange),
        CloudState.Failed => new("확인 실패", CloudTranslation.Red),
        _ => null,
    };

    SettingStatus? SignInStatus() => Current switch
    {
        CloudState.Checking => new("로그인 중", CloudTranslation.Grey),
        CloudState.KeyError => new("로그인 필요", CloudTranslation.Red),
        CloudState.SignInFailed => new("로그인 실패", CloudTranslation.Red),
        CloudState.NetworkError => new("연결 실패", CloudTranslation.Orange),
        CloudState.RateLimited => new("한도 초과", CloudTranslation.Orange),
        CloudState.Failed => new("요청 실패", CloudTranslation.Red),
        _ => SignedIn ? new("로그인됨", CloudTranslation.Green) : new("로그인 필요", CloudTranslation.Grey),
    };
}

/// <summary>The cloud translators of the chat.</summary>
public static class CloudTranslation
{
    internal const string Grey = "#C8D2DE", Green = "#6FD08C", Red = "#FF6E6E", Orange = "#FFB050";

    public static readonly CloudBackend Claude = new("Claude Haiku", "claude-haiku-5-5", false,
        "Claude API 키로 사용합니다. Max 요금제는 매월 API 크레딧(5x $100·20x $200)이 포함돼 그 안에서 쓸 수 있고, 그 밖에는 사용한 만큼 요금이 나옵니다.");

    /// <summary>Gemini 3.5 Flash-Lite: free of charge on the free tier of the Gemini API (Google's pricing page), model code "gemini-3.5-flash-lite" (Stable).</summary>
    public static readonly CloudBackend Gemini = new("Gemini Flash-Lite", "gemini-3.5-flash-lite", false,
        "Google AI Studio 무료 API 키로 사용합니다. 무료 등급은 하루 약 500회이며 미국 서부 시간 자정에 초기화됩니다.");

    public static readonly CloudBackend ChatGpt = new("ChatGPT", "", true, "ChatGPT Plus·Pro 이상 구독 사용량으로 사용합니다.");

    /// <summary>The grey line under the model choice for a model on this PC.</summary>
    public const string LocalDescription = "PC에서 직접 번역합니다. 번역 도구를 받아야 하며 무료입니다.";

    /// <summary>The value an earlier build stored for Gemini (3.8 Flash); read as <see cref="Gemini"/>'s choice.</summary>
    public const string OldGeminiChoice = "Gemini Flash";

    /// <summary>How a model choice reads in the list (a cloud one may show more than its stored value).</summary>
    public static string Label(string choice) => All.FirstOrDefault(backend => backend.Choice == choice)?.Label() ?? choice;

    /// <summary>The grey line under the model choice for the picked one.</summary>
    public static string Describe(string choice) => All.FirstOrDefault(backend => backend.Choice == choice)?.Description() ?? LocalDescription;

    public static readonly IReadOnlyList<CloudBackend> All = [Claude, Gemini, ChatGpt];

    /// <summary>The value an earlier build stored for Claude; read as <see cref="Claude"/>'s choice.</summary>
    public const string OldClaudeChoice = "Claude";

    /// <summary>The picked cloud translator; null while a model on this PC is picked.</summary>
    public static CloudBackend? Selected => All.FirstOrDefault(backend => backend.Selected);

    /// <summary>A stored model value with an old Claude or Gemini value turned into the current one; any other value as it is.</summary>
    public static string? Upgrade(string? stored) => stored?.Trim() switch
    {
        OldClaudeChoice => Claude.Choice,
        OldGeminiChoice => Gemini.Choice,
        _ => stored,
    };
}
