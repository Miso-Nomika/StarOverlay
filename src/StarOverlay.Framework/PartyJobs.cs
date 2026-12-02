namespace StarOverlay.Framework;

public static class PartyJobs
{
    public static string Name(int professionId, int talentId)
    {
        var spec = Spec(talentId);
        if (spec.Length == 0) spec = Spec(professionId);
        if (spec.Length == 0 && talentId is 1 or 2) spec = Slot(professionId, talentId);
        return spec.Length > 0 ? spec : Base(professionId);
    }

    public static bool IsSpec(string name) => SpecNames.Contains(name);

    static string Slot(int professionId, int slot)
    {
        var profession = professionId >= 10000 ? professionId / 10000 : professionId;
        return (profession, slot) switch
        {
            (1, 1) => "발도",
            (1, 2) => "월광",
            (2, 1) => "얼창",
            (2, 2) => "레이",
            (3, 1) => "무상",
            (3, 2) => "적홍",
            (4, 1) => "질풍",
            (4, 2) => "난무",
            (5, 1) => "심판",
            (5, 2) => "치유",
            (9, 1) => "암방",
            (9, 2) => "가드",
            (11, 1) => "늑대활",
            (11, 2) => "매활",
            (12, 1) => "신방",
            (12, 2) => "광휘",
            (13, 1) => "음파",
            (13, 2) => "협주",
            _ => "",
        };
    }

    static readonly HashSet<string> SpecNames =
    [
        "발도", "월광", "얼창", "레이", "무상", "적홍", "질풍", "난무",
        "심판", "치유", "암방", "가드", "늑대활", "매활", "신방", "광휘", "음파", "협주",
    ];

    public static string Spec(int talentId) => talentId switch
    {
        101 or 10001 => "발도",
        102 or 10002 => "월광",
        104 or 20001 => "얼창",
        105 or 20002 => "레이",
        124 or 30001 => "무상",
        125 or 30002 => "적홍",
        107 or 40001 => "질풍",
        108 or 40002 => "난무",
        110 or 50001 => "심판",
        111 or 50002 => "치유",
        113 or 90001 => "암방",
        114 or 90002 => "가드",
        116 or 110001 => "늑대활",
        117 or 110002 => "매활",
        122 or 120001 => "신방",
        123 or 120002 => "광휘",
        119 or 130001 => "음파",
        120 or 130002 => "협주",
        _ => "",
    };

    public static int ProfessionOf(string spec) => spec switch
    {
        "발도" or "월광" => 1,
        "얼창" or "레이" => 2,
        "무상" or "적홍" => 3,
        "질풍" or "난무" => 4,
        "심판" or "치유" => 5,
        "암방" or "가드" => 9,
        "늑대활" or "매활" => 11,
        "신방" or "광휘" => 12,
        "음파" or "협주" => 13,
        _ => 0,
    };

    public static int Normalize(int professionId) => professionId >= 10000 ? professionId / 10000 : professionId;

    /// <summary>
    /// A healer: a healing spec (치유, 협주), or one of the two healer classes (실반오라클, 비트퍼포머) whose spec is not known (shown as the class name). The
    /// other specs of those classes (심판, 음파) are not healers.
    /// </summary>
    public static bool IsHealer(int professionId, string profession) =>
        profession is "협주" or "치유" || (Normalize(professionId) is 5 or 13 && !IsSpec(profession));

    public static string Base(int professionId)
    {
        var id = professionId >= 10000 ? professionId / 10000 : professionId;
        return id switch
        {
            1 => "스톰블레이드",
            2 => "프로스트메이지",
            3 => "트윈스트라이커",
            4 => "윈드나이트",
            5 => "실반오라클",
            9 => "헤비가디언",
            11 => "디바인아처",
            12 => "실드나이트",
            13 => "비트퍼포머",
            _ => "",
        };
    }
}
