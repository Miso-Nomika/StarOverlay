using System.Collections.Concurrent;
using System.Net.Http;
using StarOverlay.Framework;

namespace StarOverlay.Host;

/// <summary>A refused or failed cloud request, with what it means for the translator (a key error, a rate limit, ...).</summary>
internal sealed class CloudFailure(CloudState state) : Exception(state.ToString())
{
    public CloudState State { get; } = state;
}

/// <summary>One cloud translator's requests (Claude, Gemini, ChatGPT).</summary>
internal interface ICloudClient
{
    CloudBackend Backend { get; }

    /// <summary>The model's answer for one line ("" = none); throws <see cref="CloudFailure"/> (or a network error) when it fails.</summary>
    Task<string> Translate(string text, string prompt, CancellationToken cancel);

    /// <summary>"등록": one tiny request with the key. ChatGPT: the sign-in.</summary>
    Task Check(CancellationToken cancel);

    /// <summary>ChatGPT: signs out. Nothing for a key.</summary>
    Task SignOut();
}

/// <summary>
/// Translates chat lines with the picked cloud translator, using the same prompt as the local model. One shared queue and worker for all of them, one line at a
/// time; a line that fails shows no translation. A key error stops the requests until the key (or sign-in) changes; a rate limit pauses them. Nothing is logged.
/// </summary>
internal static class CloudTranslator
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan RateLimitPause = TimeSpan.FromSeconds(20);
    private static readonly ConcurrentQueue<string> Queue = new();
    private static readonly ConcurrentDictionary<string, byte> Pending = new(StringComparer.Ordinal);
    private static readonly IReadOnlyList<ICloudClient> Clients = [new ClaudeClient(), new GeminiClient(), new ChatGptClient()];
    private static int _worker;
    private static int _listening;
    private static int _generation; // a new key, prompt, translator or switch-off: lines asked before are dropped
    private static long _pauseUntil;

    public static void Listen()
    {
        if (Interlocked.Exchange(ref _listening, 1) != 0) return;
        foreach (var client in Clients)
        {
            client.Backend.CheckRequested += () => _ = Task.Run(() => CheckAsync(client));
            client.Backend.SignOutRequested += () => _ = Task.Run(async () =>
            {
                Forget();
                await client.SignOut();
            });
            client.Backend.KeyChanged += Forget;
        }

        TranslationPrompt.Changed += Forget;
        TranslationModel.Changed += Forget;
        ChatGloss.Changed += () =>
        {
            if (!ChatGloss.TranslationWanted) Forget();
        };
    }

    private static void Forget()
    {
        Interlocked.Increment(ref _generation);
        while (Queue.TryDequeue(out _)) { }
        Pending.Clear();
        Interlocked.Exchange(ref _pauseUntil, 0);
    }

    public static void Request(string text)
    {
        Listen();
        var backend = CloudTranslation.Selected;
        if (backend is null || string.IsNullOrWhiteSpace(text) || !ChatGloss.TranslationWanted || !backend.Ready) return;
        if (DateTime.UtcNow.Ticks < Interlocked.Read(ref _pauseUntil)) return; // rate limited: asked again on a later call
        if (!Pending.TryAdd(text, 1)) return;
        Queue.Enqueue(text);
        if (Interlocked.CompareExchange(ref _worker, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Loop();
            }
            finally
            {
                Interlocked.Exchange(ref _worker, 0);
            }
        });
    }

    private static async Task Loop()
    {
        while (Queue.TryDequeue(out var text))
        {
            var generation = Volatile.Read(ref _generation);
            var client = Clients.FirstOrDefault(c => c.Backend.Selected);
            if (client is null || !ChatGloss.TranslationWanted || !client.Backend.Ready)
            {
                Pending.TryRemove(text, out _);
                continue;
            }

            var korean = "";
            try
            {
                using var timeout = new CancellationTokenSource(RequestTimeout);
                // the line inside <chat> markers; the user's prompt followed by the fixed "translate only, in Korean" instruction (the same for every translator)
                var answer = await client.Translate(TranslationText.Wrap(text), TranslationText.SystemPrompt(TranslationPrompt.Current), timeout.Token);
                if (!client.Backend.SignIn) client.Backend.Report(CloudState.Registered); // the key works
                else if (client.Backend.Current != CloudState.None) client.Backend.Report(CloudState.None); // signed in and working: "로그인됨"
                korean = answer.Length == 0 ? "" : TranslationText.Clean(answer, text);
            }
            catch (Exception ex)
            {
                Failed(client.Backend, ex);
            }

            Pending.TryRemove(text, out _);
            if (generation == Volatile.Read(ref _generation) && korean.Length > 0) JapaneseGloss.Store(text, korean);
        }
    }

    private static async Task CheckAsync(ICloudClient client)
    {
        try
        {
            using var timeout = new CancellationTokenSource(client.Backend.SignIn ? TimeSpan.FromMinutes(6) : RequestTimeout); // a sign-in waits for the browser
            await client.Check(timeout.Token);
            client.Backend.Report(client.Backend.SignIn ? CloudState.None : CloudState.Registered);
        }
        catch (Exception ex)
        {
            Failed(client.Backend, ex);
        }
    }

    /// <summary>What a failed request means: a key error (stop until it changes), a rate limit (pause), no connection, or another failure.</summary>
    private static void Failed(CloudBackend backend, Exception ex)
    {
        var state = ex switch
        {
            CloudFailure failure => failure.State,
            HttpRequestException or OperationCanceledException or IOException => CloudState.NetworkError,
            _ => CloudState.Failed,
        };
        backend.Report(state);
        if (state == CloudState.KeyError) Forget();
        if (state == CloudState.RateLimited) Interlocked.Exchange(ref _pauseUntil, (DateTime.UtcNow + RateLimitPause).Ticks);
    }
}
