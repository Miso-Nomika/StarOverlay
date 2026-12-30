using StarOverlay.Core;
using StarOverlay.Framework;
using Zproto;

namespace StarOverlay.Game;

/// <summary>
/// Which spec (세부 직업) a player has. What tells it, the first one there is: the buff of the spec (<see cref="SpecBuffs"/>); for the own character what the game itself says
/// (<see cref="PlayerSpec"/>); a used skill only that spec has; the spec saved as confirmed. A spec of another class than the one the player has now is never used, and with nothing to go by the player
/// has only a class. It is decided again only when one of these changes.
/// </summary>
public sealed partial class GameCapture
{
    enum SpecSource
    {
        None,
        Buff,
        Game,
        Proven,
        Saved,
    }

    void DecideSpec(long uuid, Fighter fighter)
    {
        var job = PartyJobs.Normalize(fighter.ProfessionId);
        if (job == 0 && fighter.SpecBuffs.Count > 0)
        {
            fighter.ProfessionId = job = PartyJobs.ProfessionOf(fighter.SpecBuffs[^1].Spec);
        }

        var self = uuid == Volatile.Read(ref _self);
        if (job == 0 && self) fighter.ProfessionId = job = PartyJobs.ProfessionOf(PlayerSpec.Current);
        (fighter.Spec, fighter.SpecFrom) = ("", SpecSource.None);
        if (job == 0) return;

        bool Fits(string spec) => PartyJobs.ProfessionOf(spec) == job;
        var buff = fighter.SpecBuffs.FindLast(known => Fits(known.Spec)).Spec ?? "";
        if (buff.Length > 0)
        {
            fighter.ProvenSpec = buff; // it stays while the buff is away for a moment (the spec is being changed), and an older proof does not come back
            (fighter.Spec, fighter.SpecFrom) = (buff, SpecSource.Buff);
        }
        else if (self && Fits(PlayerSpec.Current)) (fighter.Spec, fighter.SpecFrom) = (PlayerSpec.Current, SpecSource.Game);
        else if (Fits(fighter.ProvenSpec)) (fighter.Spec, fighter.SpecFrom) = (fighter.ProvenSpec, SpecSource.Proven);
        else if (SpecBook.IsChecked(uuid >> 16, out var saved) && Fits(saved)) (fighter.Spec, fighter.SpecFrom) = (saved, SpecSource.Saved);
    }

    /// <summary>One buff came or changed. Returns whether it tells a spec that was not known from it before.</summary>
    static bool AddSpecBuff(Fighter fighter, int uuid, int buffId)
    {
        if (!SpecBuffs.TryGet(buffId, out var spec) || fighter.SpecBuffs.Contains((uuid, spec))) return false;
        fighter.SpecBuffs.RemoveAll(known => known.Uuid == uuid);
        fighter.SpecBuffs.Add((uuid, spec));
        return true;
    }

    static bool RemoveSpecBuff(Fighter fighter, int uuid) =>
        fighter.SpecBuffs.Count > 0 && fighter.SpecBuffs.RemoveAll(known => known.Uuid == uuid) > 0;

    /// <summary>All the buffs a player has now (sent when the player appears): what they do not contain is gone.</summary>
    void ReadSpecBuffs(long uuid, Fighter fighter, IEnumerable<BuffInfo> infos)
    {
        fighter.SpecBuffs.Clear();
        foreach (var info in infos) AddSpecBuff(fighter, info.BuffUuid != 0 ? info.BuffUuid : info.BaseId, info.BaseId);
        DecideSpec(uuid, fighter);
    }

    void SetProfession(long uuid, Fighter fighter, int professionId)
    {
        if (fighter.ProfessionId == professionId) return;
        if (PartyJobs.Normalize(fighter.ProfessionId) != PartyJobs.Normalize(professionId)) fighter.ProvenSpec = "";
        fighter.ProfessionId = professionId;
        DecideSpec(uuid, fighter);
    }

    /// <summary>The game told the own spec (through the agent).</summary>
    internal void OnPlayerSpec()
    {
        lock (_gate) DecideSelf();
    }

    void DecideSelf()
    {
        if (_self != 0 && _fighters.TryGetValue(_self, out var me)) DecideSpec(_self, me);
    }

    void NoteProfession(long uuid, Fighter fighter, int skillId)
    {
        var (profession, spec) = SpecFromSkill(skillId);
        if (spec.Length == 0)
        {
            if (fighter.ProfessionId == 0 && ProfessionFromSkill(skillId) is var job and not 0) SetProfession(uuid, fighter, job);
            return;
        }

        if (fighter.ProfessionId == 0) SetProfession(uuid, fighter, profession);
        if (fighter.SpecFrom == SpecSource.Buff || fighter.ProvenSpec == spec || PartyJobs.Normalize(fighter.ProfessionId) != profession) return;
        fighter.ProvenSpec = spec;
        DecideSpec(uuid, fighter);
    }

    static (int Profession, string Spec) SpecFromSkill(int skillId) => skillId switch
    {
        1714 or 1734 => (1, "발도"),
        1715 or 1738 or 179906 => (1, "월광"),
        120901 or 120902 => (2, "얼창"),
        1241 => (2, "레이"),
        160102 or 2208181 or 2208172 => (3, "무상"),
        1606 or 1621 or 1622 or 35104 => (3, "적홍"),
        1405 or 1418 => (4, "질풍"),
        1419 => (4, "난무"),
        1518 or 1541 or 21402 => (5, "심판"),
        20301 => (5, "치유"),
        1941 or 2201240 => (9, "암방"),
        1930 or 1931 or 1934 or 1935 => (9, "가드"),
        2292 or 1700820 or 1700825 or 1700827 => (11, "늑대활"),
        220112 or 2203622 or 220106 => (11, "매활"),
        2405 or 2411 or 2206401 => (12, "신방"),
        2406 or 55412 or 55417 => (12, "광휘"),
        2321 or 2335 => (13, "음파"),
        2301 or 2336 or 2361 or 55302 => (13, "협주"),
        _ => (0, ""),
    };

    static int ProfessionFromSkill(int skillId) => skillId switch
    {
        1701 or 1705 or 1713 or 1714 or 1715 or 1716 or 1717 or 1718 or 1719 or 1720 or 1724 or 1728 or 1730 or 1731 => 1,
        1201 or 1210 or 1211 or 1239 or 1240 or 1241 or 1242 or 1243 or 1244 or 1245 or 1246 or 1248 => 2,
        1601 or 1605 or 1606 or 1607 or 1608 or 1609 or 1610 or 1611 or 1612 or 1613 or 1614 or 1615 or 1616 or 1617 or 1618 or 1621 => 3,
        1401 or 1410 or 1418 or 1419 or 1420 or 1421 or 1422 or 1423 or 1424 or 1425 or 1426 or 1430 or 1431 => 4,
        1501 or 1507 or 1509 or 1518 or 1519 or 1520 or 1521 or 1522 or 1523 or 1524 or 1527 or 1528 or 1529 or 1531 => 5,
        1901 or 1907 or 1917 or 1922 or 1923 or 1924 or 1925 or 1926 or 1927 or 1930 or 1932 or 1936 or 1937 or 1938 or 1940 => 9,
        2201 or 2209 or 2220 or 2222 or 2230 or 2231 or 2232 or 2233 or 2234 or 2235 or 2237 or 2238 => 11,
        2401 or 2405 or 2406 or 2407 or 2408 or 2409 or 2410 or 2412 or 2414 or 2415 or 2419 or 2420 or 2421 => 12,
        2301 or 2306 or 2307 or 2308 or 2309 or 2310 or 2311 or 2312 or 2313 or 2314 or 2315 or 2316 or 2321 or 2335 or 2336 => 13,
        _ => 0,
    };
}
