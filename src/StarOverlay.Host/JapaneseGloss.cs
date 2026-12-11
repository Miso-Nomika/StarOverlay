using System.Collections.Concurrent;
using System.Text;
using StarOverlay.Framework;

namespace StarOverlay.Host;

internal static class JapaneseGloss
{
    private static readonly ConcurrentDictionary<string, string> Korean = new(StringComparer.Ordinal);
    private static int _revision;
    private static int _listening;
    private static long _afterTicks = DateTime.MinValue.Ticks;

    public static int Revision => Volatile.Read(ref _revision);

    public static void Listen()
    {
        if (Interlocked.Exchange(ref _listening, 1) != 0) return;
        TranslationPrompt.Changed += () => Volatile.Write(ref _afterTicks, DateTime.Now.Ticks);
        ChatGloss.Changed += Touch;
    }

    public static void Touch() => Interlocked.Increment(ref _revision);

    public static void Store(string text, string korean)
    {
        if (korean.Length == 0) return;
        if (Korean.TryAdd(text, korean)) Interlocked.Increment(ref _revision);
    }

    /// <summary>Text plus romaji and Korean lines, as the overlay chat shows it.</summary>
    public static string Body(string text, DateTime at)
    {
        var (romaji, korean) = Parts(text, at);
        if (romaji.Length == 0 && korean.Length == 0) return text;
        var body = new StringBuilder(text);
        if (romaji.Length > 0) body.Append('\n').Append(romaji);
        if (korean.Length > 0) body.Append('\n').Append(korean);
        return body.ToString();
    }

    /// <summary>
    /// Romaji and Korean translation for a Japanese line, separately (the in-game window draws them as its own lines).
    /// Empty strings when the text is not Japanese, the option is off, or the translation is not ready yet
    /// (it is requested here when <paramref name="request"/>, i.e. the chat window shows the line, and appears on a later call).
    /// </summary>
    public static (string Romaji, string Korean) Parts(string text, DateTime at, bool request = true)
    {
        Listen();
        if (!JapaneseScript.IsJapanese(text)) return ("", "");
        var showIme = ChatGloss.ShowIme;
        var showTranslation = ChatGloss.ShowTranslation;
        if (!showIme && !showTranslation) return ("", "");

        var romaji = showIme ? RomajiOf(text) : "";

        if (!showTranslation) return (romaji, "");
        if (Korean.TryGetValue(text, out var korean) && korean.Length > 0) return (romaji, korean);
        if (request && at.Ticks >= Volatile.Read(ref _afterTicks))
        {
            if (CloudTranslation.Selected is not null) CloudTranslator.Request(text); // a cloud translator picked: the local llama-server is not started
            else QwenTranslator.Request(text);
        }
        return (romaji, "");
    }

    /// <summary>How many romaji lines are kept; beyond it the cache starts again (the chat keeps a few hundred lines).</summary>
    internal const int RomajiKeep = 2000;

    private static readonly ConcurrentDictionary<string, string> RomajiCache = new(StringComparer.Ordinal);

    /// <summary>The romaji of a line (empty when it reads the same as the text). The same text gives the same romaji, so it is worked out once, not ten times a second.</summary>
    internal static string RomajiOf(string text)
    {
        if (RomajiCache.TryGetValue(text, out var known)) return known;
        string romaji;
        try
        {
            romaji = JapaneseScript.Romaji(text);
        }
        catch (Exception)
        {
            return ""; // not kept: it is tried again next time
        }

        if (string.Equals(romaji, text, StringComparison.Ordinal)) romaji = "";
        if (RomajiCache.Count >= RomajiKeep) RomajiCache.Clear();
        RomajiCache[text] = romaji;
        return romaji;
    }
}
