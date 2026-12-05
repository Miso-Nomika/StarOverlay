#if DEV_TOOLS
using System.Text;

namespace StarOverlay.Framework;

/// <summary>
/// Development build only: what the game client sent to the server, as the service saw it on the wire. The service records every packet the client sends
/// (<see cref="Record"/>); the packet viewer plugin shows how often each kind went out and the latest skill and target packets.
/// </summary>
public static class PacketDebug
{
    private const int MaxLines = 400;
    private static readonly object Gate = new();
    private static readonly Dictionary<string, List<DateTime>> Times = new();
    private static readonly Dictionary<string, long> Totals = new();
    private static readonly List<string> Lines = new();
    private static int _holders;

    public static bool Active { get { lock (Gate) return _holders > 0; } }

    /// <summary>Raised when <see cref="Active"/> changes: the development logs (packet-diag, tornado-diag, target-diag, sticker-diag) are written only while the packet viewer is on.</summary>
    public static event Action? Changed;

    /// <summary>The packet viewer plugin counts itself in; nothing is recorded while no instance is loaded.</summary>
    public static void SetActive(bool on)
    {
        bool before, after;
        lock (Gate)
        {
            before = _holders > 0;
            _holders = Math.Max(0, _holders + (on ? 1 : -1));
            after = _holders > 0;
            if (_holders == 0) Clear();
        }

        if (before != after) Changed?.Invoke();
    }

    public static void Clear()
    {
        lock (Gate)
        {
            Times.Clear();
            Totals.Clear();
            Lines.Clear();
        }
    }

    /// <summary>One packet the client sent: its kind ("UseSkill"), and for the kinds worth reading a detail text (skill, target, position); empty for the others.</summary>
    public static void Record(string kind, string detail, DateTime time)
    {
        lock (Gate)
        {
            if (_holders == 0) return;
            if (!Times.TryGetValue(kind, out var list)) Times[kind] = list = new List<DateTime>();
            list.Add(time);
            Totals[kind] = Totals.GetValueOrDefault(kind) + 1;
            if (detail.Length == 0) return;
            Lines.Add(time.ToString("HH:mm:ss.fff") + " " + kind + " " + detail);
            if (Lines.Count > MaxLines) Lines.RemoveRange(0, Lines.Count - MaxLines);
        }
    }

    /// <summary>The window text: per kind the packets of the last second and the total, then the latest detail lines (newest first).</summary>
    public static string Summary(int lines)
    {
        lock (Gate)
        {
            var now = DateTime.Now;
            var text = new StringBuilder();
            foreach (var (kind, list) in Times.OrderByDescending(item => Totals[item.Key]).Take(10))
            {
                list.RemoveAll(t => (now - t).TotalSeconds > 1);
                text.Append(kind).Append(" · 최근 1초 ").Append(list.Count).Append("개 · 합계 ").Append(Totals[kind]).Append('\n');
            }

            if (text.Length == 0) return "보낸 패킷이 아직 없습니다";
            text.Append("<color=#9ea9bb>─ 스킬·목표 패킷(최신순) ─</color>");
            foreach (var line in Enumerable.Reverse(Lines).Take(lines)) text.Append('\n').Append(line.Replace('<', '‹').Replace('>', '›'));
            return text.ToString();
        }
    }
}
#endif
