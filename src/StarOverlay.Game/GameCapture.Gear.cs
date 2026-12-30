using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using BPSR_ZDPSLib;
using StarOverlay.Core;
using StarOverlay.Framework;
using StarOverlay.Game.Packets;
using Google.Protobuf;
using Zproto;
using static Zproto.WorldNtfCsharp.Types;
using WorldNtf = BPSR_ZDPSLib.ServiceMethods.WorldNtf;
using TeamNtf = BPSR_ZDPSLib.ServiceMethods.GrpcTeamNtf;
using ChatNtf = BPSR_ZDPSLib.ServiceMethods.ChitChatNtf;
using WorldCall = BPSR_ZDPSLib.ServiceMethods.WorldProxy;

namespace StarOverlay.Game;

public sealed partial class GameCapture
{
    /// <summary>Whether the worn gear is the real far sea (the part of the table "far" and the light red name).</summary>
    static bool IsFarSea(string weapon) =>
        weapon.Equals(FarSeaGear.RealWeapon, StringComparison.OrdinalIgnoreCase);

    void ReadEquip(CodedInputStream reader, long uuid, Fighter fighter)
    {
        var equips = new List<(int Id, int Slot)>(12);
        while (!reader.IsAtEnd)
        {
            reader.ReadLength();
            var equip = new EquipNine();
            reader.ReadMessage(equip);
            equips.Add((equip.EquipID, (int)equip.Slot));
        }

        fighter.Equips = equips.ToArray();
        ApplyEquip(uuid, fighter);
    }

    /// <summary>
    /// Reads the far sea weapon and the job out of what a person wears. Kept apart from reading the packet so it can run again when the
    /// game's equipment tables arrive after the person was seen (the job is worked out from those tables).
    /// </summary>
    void ApplyEquip(long uuid, Fighter fighter)
    {
        var high = false;
        var low = false;
        var profession = 0;
        var weaponJob = 0;
        foreach (var (equipId, slot) in fighter.Equips)
        {
            var farSea = FarSeaGear.WeaponOf(equipId);
            if (farSea == FarSeaGear.RealWeapon) high = true;
            else if (farSea == FarSeaGear.OldWeapon) low = true;
            if (!GearJobs.TryGet(equipId, out var job)) continue;
            if (slot == 200) weaponJob = job;
            else if (profession == 0) profession = job;
        }

        fighter.Weapon = high ? FarSeaGear.RealWeapon : low ? FarSeaGear.OldWeapon : "";
        fighter.EquipKnown = true;
        if (fighter.ProfessionId == 0)
            SetProfession(uuid, fighter, weaponJob != 0 ? weaponJob : profession);
    }

    /// <summary>The equipment tables arrived: everybody seen so far is judged again from what they wear.</summary>
    void RecomputeEquip()
    {
        lock (_gate)
        {
            foreach (var pair in _fighters)
            {
                var fighter = pair.Value;
                if (fighter.Equips.Length == 0) continue;
                ApplyEquip(pair.Key, fighter);
            }
        }
    }

    readonly BuffClock _buffClock = new();

    /// <summary>Now in Unix ms of this PC's clock (tests replace it).</summary>
    internal Func<long> NowMs { get; set; } = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>Remembers when the buff ends on this PC's clock, from the creation time and the duration the game sent (ms).</summary>
    void NoteEnd(ActiveBuff buff, long createdMs, long durationMs)
    {
        var now = NowMs();
        _buffClock.Observe(createdMs, now);
        buff.EndsAtMs = _buffClock.EndsAt(createdMs, durationMs / 1000.0, now);
    }

    void ReadBuffs(long uuid, Fighter fighter, BuffEffectSync sync)
    {
        var specBuffs = false;
        foreach (var effect in sync.BuffEffects)
        {
            if (effect.Type == EBuffEventType.BuffEventRemove)
            {
                fighter.Buffs.Remove(effect.BuffUuid);
                specBuffs |= RemoveSpecBuff(fighter, effect.BuffUuid);
                continue;
            }

            if (!fighter.Buffs.TryGetValue(effect.BuffUuid, out var buff))
                buff = new ActiveBuff();
            foreach (var logic in effect.LogicEffect)
            {
                if (logic.RawData == null || logic.RawData.Length == 0) continue;
                if (logic.EffectType == EBuffEffectLogicPbType.BuffEffectAddBuff)
                {
                    var info = BuffInfo.Parser.ParseFrom(logic.RawData);
                    if (info.BaseId != 0) buff.Id = info.BaseId;
                    if (info.Duration > 0) buff.Duration = info.Duration / 1000.0;
                    NoteEnd(buff, info.CreateTime, info.Duration);
                    if (info.Layer > 0) buff.Stacks = info.Layer;
                    else if (buff.Stacks <= 0) buff.Stacks = 1;
                    var skill = info.FightSourceInfo?.SourceConfigId ?? 0;
                    if (skill != 0) buff.SkillId = skill;
                }
                else if (logic.EffectType == EBuffEffectLogicPbType.BuffEffectBuffChange)
                {
                    var change = BuffChange.Parser.ParseFrom(logic.RawData);
                    if (change.Duration > 0)
                    {
                        buff.Duration = change.Duration / 1000.0;
                        NoteEnd(buff, change.CreateTime, change.Duration);
                    }

                    if (change.Layer > 0) buff.Stacks = change.Layer;
                }
            }

            if (buff.Id == 0) continue;
            fighter.Buffs[effect.BuffUuid] = buff;
            specBuffs |= AddSpecBuff(fighter, effect.BuffUuid, buff.Id);
        }

        if (specBuffs) DecideSpec(uuid, fighter);

        NoteMeals(fighter);
    }

    void ReadBuffList(Fighter fighter, IEnumerable<BuffInfo> infos)
    {
        var present = new HashSet<int>();
        foreach (var info in infos)
        {
            if (info.BaseId == 0) continue;
            var key = info.BuffUuid != 0 ? info.BuffUuid : info.BaseId;
            present.Add(key);
            if (!fighter.Buffs.TryGetValue(key, out var buff))
                buff = new ActiveBuff();
            buff.Id = info.BaseId;
            if (info.Duration > 0) buff.Duration = info.Duration / 1000.0;
            NoteEnd(buff, info.CreateTime, info.Duration);
            if (info.Layer > 0) buff.Stacks = info.Layer;
            else if (buff.Stacks <= 0) buff.Stacks = 1;
            var skill = info.FightSourceInfo?.SourceConfigId ?? 0;
            if (skill != 0) buff.SkillId = skill;
            fighter.Buffs[key] = buff;
        }

        foreach (var key in fighter.Buffs.Keys.ToArray())
        {
            var id = fighter.Buffs[key].Id;
            if (!_cuisine.Contains(id) && !_syrup.Contains(id)) continue;
            if (!present.Contains(key)) fighter.Buffs.Remove(key);
        }

        NoteMeals(fighter);
    }

    void NoteMeals(Fighter fighter)
    {
        var cuisine = new List<string>();
        var syrup = new List<string>();
        var seenCuisine = new HashSet<int>();
        var seenSyrup = new HashSet<int>();
        foreach (var buff in fighter.Buffs.Values)
        {
            if (_cuisine.Contains(buff.Id) && seenCuisine.Add(buff.Id))
                cuisine.Add(MealEffect(buff.Id));
            if (_syrup.Contains(buff.Id) && seenSyrup.Add(buff.Id))
                syrup.Add(MealEffect(buff.Id));
        }

        fighter.Cuisine = cuisine.Count > 0;
        fighter.Syrup = syrup.Count > 0;
        fighter.CuisineEffect = JoinEffects(cuisine);
        fighter.SyrupEffect = JoinEffects(syrup);
    }

    string MealEffect(int id)
    {
        if (!_buffMeta.TryGetValue(id, out var meta)) return "";
        return meta.Description.Length > 0 ? meta.Description : meta.Name;
    }

    static string JoinEffects(List<string> effects) =>
        string.Join("\n", effects.Where(effect => effect.Length > 0).Distinct());

    void OpenSpecStore()
    {
        try
        {
            var path = Path.Combine(AppStorage.Root(), "spec.db");
            _specStore = new SpecStore(path);
            _specStore.Load();
        }
        catch (Exception)
        {
            _specStore?.Dispose();
            _specStore = null;
        }
    }
}
