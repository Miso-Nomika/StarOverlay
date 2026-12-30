namespace StarOverlay.Game;

/// <summary>
/// The buff that tells a player's spec (세부 직업): the first talent of each spec gives its owner one of its own (the game's TalentStageTable.RootId, then the "add buff" effect of that talent in
/// TalentTable), and the server sends it with everybody who appears. The classes 8, 10, 14, 15 and 16 have no spec in those tables.
/// </summary>
static class SpecBuffs
{
    static readonly Dictionary<int, string> Specs = new()
    {
        [2200320] = "발도", [2200590] = "월광",
        [2204300] = "얼창", [2204120] = "레이",
        [2208130] = "무상", [2208430] = "적홍",
        [2205300] = "질풍", [2205290] = "난무",
        [2202110] = "심판", [2202340] = "치유",
        [2201330] = "암방", [2201320] = "가드",
        [2203260] = "늑대활", [2203290] = "매활",
        [2206090] = "신방", [2206190] = "광휘",
        [2207090] = "음파", [2207180] = "협주",
    };

    public static bool TryGet(int buffId, out string spec) => Specs.TryGetValue(buffId, out spec!);
}
