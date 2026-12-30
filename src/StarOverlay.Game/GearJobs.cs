using System.Text.Json;

namespace StarOverlay.Game;

/// <summary>
/// The job of a worn weapon or armor piece, for a player whose job the server did not tell. The list that ships with the program covers the older seasons; the game's own equipment table (saved by
/// the agent) is read as well, and its answer wins.
/// </summary>
static class GearJobs
{
    static readonly Dictionary<int, int> Shipped = [];
    static volatile Dictionary<int, int> _live = [];

    // the parts that tell a job: the weapon (200) and the armor (201-204)
    static bool IsJobPart(int part) => part is >= 200 and <= 204;

    /// <summary>A weapon or an armor piece made for one job tells that job. Returns how many are known from the table (0 when the file is missing or unreadable).</summary>
    public static int UseTable(string equipPath)
    {
        try
        {
            if (!File.Exists(equipPath)) return 0;
            var jobs = new Dictionary<int, int>();
            using var stream = File.OpenRead(equipPath);
            using var document = JsonDocument.Parse(stream);
            foreach (var entry in document.RootElement.EnumerateObject())
            {
                if (!int.TryParse(entry.Name, out var id)) continue;
                var row = entry.Value;
                if (row.TryGetProperty("EquipPart", out var part) && part.TryGetInt32(out var p) && IsJobPart(p)
                    && row.TryGetProperty("EquipProfession", out var list) && list.ValueKind == JsonValueKind.Array && list.GetArrayLength() == 1
                    && list[0].TryGetInt32(out var job) && job > 0)
                    jobs[id] = job;
            }

            if (jobs.Count > 0) _live = jobs;
            return jobs.Count;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    static GearJobs()
    {
        using var stream = typeof(GearJobs).Assembly.GetManifestResourceStream("StarOverlay.Game.Data.GearJobs.txt");
        if (stream == null) return;
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            var part = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (part.Length == 2 && int.TryParse(part[0], out var equip) && int.TryParse(part[1], out var job)) Shipped[equip] = job;
        }
    }

    public static bool TryGet(int equipId, out int job) => _live.TryGetValue(equipId, out job) || Shipped.TryGetValue(equipId, out job);
}
