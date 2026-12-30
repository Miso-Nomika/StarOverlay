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
    internal void OnAppear(ReadOnlySpan<byte> payload, ExtraPacketData _)
    {
        try
        {
            var message = SyncNearEntities.Parser.ParseFrom(payload);
            lock (_gate)
            {
                if (message.Appear != null)
                {
                    if (_freshRoster)
                    {
                        _freshRoster = false;
                        _awaitSelf = false;
                    }

                    foreach (var entity in message.Appear)
                    {
                        if (entity.Uuid == 0) continue;
                        if (IsPlayer(entity.Uuid))
                        {
                            if (!TrackPlayer(entity.Uuid)) continue;
                            var fighter = Take(entity.Uuid);
                            fighter.Sight = Sight.In;
                            fighter.FarDead = null;
                            fighter.State = -1; // what happened out of sight is not known: the attributes that come with the player tell it
                            if (entity.Attrs?.Attrs != null) ReadAttrs(fighter, entity.Attrs.Attrs, entity.Uuid);
                            if (entity.BuffInfos != null)
                            {
                                ReadBuffList(fighter, entity.BuffInfos.BuffInfos);
                                ReadSpecBuffs(entity.Uuid, fighter, entity.BuffInfos.BuffInfos);
                            }

                            if (entity.BuffEffect != null) ReadBuffs(entity.Uuid, fighter, entity.BuffEffect);
                            TraceView(entity.Uuid, inView: true);
                        }
                        else if (IsMonster(entity.Uuid))
                            ReadMonster(entity.Uuid, entity.Attrs?.Attrs);
                    }
                }

                if (message.Disappear != null)
                {
                    foreach (var gone in message.Disappear)
                    {
                        if (IsPlayer(gone.Uuid) && _fighters.TryGetValue(gone.Uuid, out var left))
                        {
                            left.Sight = Sight.Out;
                            TraceLife(gone.Uuid, left, "gone", (long)gone.Type, left.Dead);
                        }

                        if (IsPlayer(gone.Uuid)) TraceView(gone.Uuid, inView: false);
                        if (!IsMonster(gone.Uuid)) continue;
                        if (gone.Type == EDisappearType.EdisappearDead) NoteMonsterDead(gone.Uuid, fromHit: false);
                        else NoteMonsterGone(gone.Uuid, gone.Type);
                    }
                }

                _seen = true;
                _appear++;
            }
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            Interlocked.Increment(ref _errors);
        }
    }

    internal void OnDelta(ReadOnlySpan<byte> payload, ExtraPacketData _)
    {
        try
        {
            var message = SyncNearDeltaInfo.Parser.ParseFrom(payload);
            if (message.DeltaInfos == null) return;
            lock (_gate)
            {
                foreach (var delta in message.DeltaInfos) ReadDelta(delta);
                _seen = true;
                _delta++;
            }
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            Interlocked.Increment(ref _errors);
        }
    }

    void OnMe(ReadOnlySpan<byte> payload, ExtraPacketData _)
    {
        try
        {
            var message = SyncToMeDeltaInfo.Parser.ParseFrom(payload);
            var mine = message.DeltaInfo;
            if (mine == null) return;
            lock (_gate)
            {
                var known = _self;
                if (mine.Uuid != 0) _self = mine.Uuid;
                AdmitSelf(mine.Uuid);
                if (_self != known) DecideSelf();
                if (mine.BaseDelta != null) ReadDelta(mine.BaseDelta);
                _seen = true;
                _delta++;
            }
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            Interlocked.Increment(ref _errors);
        }
    }

    void ReadDelta(AoiSyncDelta delta)
    {
        if (delta.Uuid != 0 && IsPlayer(delta.Uuid) && TrackPlayer(delta.Uuid))
        {
            var fighter = Take(delta.Uuid);
            if (fighter.Sight == Sight.Unknown) fighter.Sight = Sight.In; // the capture began while the player was there; once gone, only an appearance brings the player back
            if (delta.Attrs?.Attrs != null) ReadAttrs(fighter, delta.Attrs.Attrs, delta.Uuid);
            if (delta.BuffEffect != null) ReadBuffs(delta.Uuid, fighter, delta.BuffEffect);
        }
        else if (delta.Uuid != 0 && IsMonster(delta.Uuid) && delta.Attrs?.Attrs != null)
            ReadMonster(delta.Uuid, delta.Attrs.Attrs);

        var damages = delta.SkillEffects?.Damages;
        if (damages == null) return;
        foreach (var hit in damages) ReadHit(hit, delta.Uuid);
    }

    void ReadHit(SyncDamageInfo hit, long target)
    {
        if (hit.OwnerId == 0) return;
        var attacker = hit.TopSummonerId != 0 ? hit.TopSummonerId : hit.AttackerUuid;
        if (attacker == 0 || !IsPlayer(attacker) || !TrackPlayer(attacker)) return;
        var fighter = Take(attacker);
        NoteProfession(attacker, fighter, hit.OwnerId);
        if (hit.IsMiss || hit.Type == EDamageType.Heal) return;
        var amount = hit.Value != 0 ? hit.Value : hit.LuckyValue;
        if (amount < 0) amount = hit.HpLessenValue > 0 ? hit.HpLessenValue : 0;
        if (amount <= 0) return;
        fighter.Damage += amount;
        if (!fighter.Skills.TryGetValue(hit.OwnerId, out var skill))
        {
            skill = new SkillAcc();
            fighter.Skills[hit.OwnerId] = skill;
        }

        skill.Damage += amount;
        skill.Hits++;
        _hits++;
        NoteHit(attacker);
        if (hit.IsCrit || (hit.TypeFlag & 1) == 1) skill.Crits++;
        if ((hit.TypeFlag & 4) == 4) skill.Luckies++;
        if (hit.IsDead && target != 0)
        {
            if (IsPlayer(target))
            {
                var victim = Take(target);
                var was = victim.Dead;
                victim.Dead = true;
                victim.FarDead = null;
                TraceLife(target, victim, "IsDead", hit.OwnerId, was);
            }
            else if (IsMonster(target)) NoteMonsterDead(target, fromHit: true);
        }
    }

    void ReadAttrs(Fighter fighter, IEnumerable<Attr> attrs, long uuid = 0)
    {
        foreach (var attr in attrs)
        {
            if ((EAttrType)attr.Id == EAttrType.AttrCombatState)
            {
                var state = attr.RawData == null || attr.RawData.Length == 0
                    ? 0
                    : new CodedInputStream(attr.RawData.ToByteArray()).ReadInt32();
                NoteCombatant(uuid, state > 0);
                if (uuid != 0 && uuid == Volatile.Read(ref _self)) LiveCombat.SetSelfInCombat(state > 0);
                continue;
            }

            if ((EAttrType)attr.Id == EAttrType.AttrHp)
            {
                NotePlayerHp(uuid, fighter, ReadHp(attr));
                continue;
            }

            if ((EAttrType)attr.Id == EAttrType.AttrState)
            {
                NotePlayerState(uuid, fighter, attr.RawData == null || attr.RawData.Length == 0 ? 0 : new CodedInputStream(attr.RawData.ToByteArray()).ReadInt32());
                continue;
            }

            if (attr.Id == 0 || attr.RawData == null || attr.RawData.Length == 0) continue;
            var reader = new CodedInputStream(attr.RawData.ToByteArray());
            switch ((EAttrType)attr.Id)
            {
                case EAttrType.AttrName:
                    var name = reader.ReadString().Trim();
                    if (name.Length > 0) fighter.Name = name;
                    break;
                case EAttrType.AttrProfessionId:
                    SetProfession(uuid, fighter, reader.ReadInt32());
                    break;
                case EAttrType.AttrFightPoint:
                    fighter.FightPoint = SpecBook.AcceptFightPoint(reader.ReadInt32(), fighter.FightPoint); // 10만 or more (some dungeons) is ignored
                    break;
                case EAttrType.AttrSeasonStrength:
                    fighter.Season = reader.ReadInt32();
                    break;
                case EAttrType.AttrEquipData:
                    ReadEquip(reader, uuid, fighter);
                    break;
                case EAttrType.AttrSkillLevelIdList:
                    ReadSkillLevels(reader, fighter);
                    break;
                case EAttrType.AttrPos:
                    var pos = Vec3.Parser.ParseFrom(reader);
                    fighter.X = pos.X;
                    fighter.Z = pos.Z;
                    fighter.HasPos = true;
                    break;
            }
        }
    }

    /// <summary>
    /// Whether a player is dead is told by the state the server gives (the game's own party list goes by it too, before the health): dead from the dead state until another state. Health above 0
    /// in between (a late heal, another maximum) is no revival. The health and the killing hit tell it as well, for a death whose state has not come.
    /// </summary>
    void NotePlayerState(long uuid, Fighter fighter, int state)
    {
        var was = fighter.Dead;
        if (state == (int)EActorState.ActorStateDead) fighter.Dead = true;
        else if (fighter.State == (int)EActorState.ActorStateDead) fighter.Dead = false;
        fighter.State = state;
        fighter.FarDead = null;
        TraceLife(uuid, fighter, "state", state, was);
    }

    void NotePlayerHp(long uuid, Fighter fighter, long hp)
    {
        var was = fighter.Dead;
        if (hp <= 0) fighter.Dead = true;
        else if (fighter.State != (int)EActorState.ActorStateDead) fighter.Dead = false;
        fighter.FarDead = null;
        TraceLife(uuid, fighter, "health", hp, was);
    }

    void NoteHit(long attacker)
    {
        var arm = LiveCombat.CombatArm;
        if (arm != _combatArm)
        {
            _combatArm = arm;
            _fighting.Clear();
        }

        NoteCombatant(attacker, true);
    }

    void NoteCombatant(long uuid, bool fighting)
    {
        if (uuid == 0 || !IsPlayer(uuid)) return;
        if (fighting)
        {
            if (_fighting.Add(uuid) && _fighting.Count == 1)
                LiveCombat.NoteCombat();
            return;
        }

        _fighting.Remove(uuid);
    }

    /// <summary>The health in an attribute: the game sends the value 0 as an attribute without data (seen with AttrState, whose 0 always comes empty).</summary>
    static long ReadHp(Attr attr) =>
        attr.RawData == null || attr.RawData.Length == 0 ? 0 : new CodedInputStream(attr.RawData.ToByteArray()).ReadInt64();

    void ReadMonster(long uuid, IEnumerable<Attr>? attrs)
    {
        if (attrs == null) return;
        if (_monsters.TryGetValue(uuid, out var known)) known.Gone = false;
        foreach (var attr in attrs)
        {
            if ((EAttrType)attr.Id == EAttrType.AttrHp)
            {
                NoteMonsterHp(uuid, ReadHp(attr));
                continue;
            }

            if (attr.RawData == null || attr.RawData.Length == 0) continue;
            var reader = new CodedInputStream(attr.RawData.ToByteArray());
            switch ((EAttrType)attr.Id)
            {
                case EAttrType.AttrId:
                    NoteMonsterId(uuid, reader.ReadInt32());
                    break;
                case EAttrType.AttrState:
                    NoteMonsterState(uuid, reader.ReadInt32());
                    break;
                case EAttrType.AttrMaxHp:
                    NoteMonsterMaxHp(uuid, reader.ReadInt64());
                    break;
            }
        }
    }

    void NoteMonsterId(long uuid, int id)
    {
        if (id <= 0) return;
        var monster = TakeMonster(uuid);
        var first = monster.Id != id;
        monster.Id = id;
        if (first && _bosses.Contains(id))
        {
            TraceBoss("appeared", uuid, monster);
            foreach (var pair in _monsters)
            {
                var other = pair.Value;
                if (pair.Key == uuid || other.Id != id || other.Dead || other.Lowest >= 0.9) continue;
                other.Lowest = 1;
                CloseFightByWipe($"a new boss {id} appeared while the earlier one was hurt and alive");
                break;
            }
        }

        if (monster.Dead) EndWhenBossesAreDown();
    }

    void NoteMonsterState(long uuid, int state)
    {
        var monster = TakeMonster(uuid);
        if (state == (int)EActorState.ActorStateDead)
        {
            NoteMonsterDead(uuid, fromHit: false);
            return;
        }

        // born again after being hurt: the boss was reset
        if (state == (int)EActorState.ActorStateBorn && monster.Lowest < 0.9 && monster.Id > 0 && _bosses.Contains(monster.Id))
        {
            monster.Lowest = 1;
            CloseFightByWipe($"boss {monster.Id} was born again");
        }

        monster.SeenAlive = true;
        if (monster.Hp != 0) Revive(monster); // with no health left it is only the way it dies: health brings it back, not a state
    }

    static void Revive(Monster monster)
    {
        if (!monster.Dead) return;
        monster.Dead = false;
        monster.Closed = false;
    }

    void NoteMonsterMaxHp(long uuid, long maxHp)
    {
        if (maxHp > 0) TakeMonster(uuid).MaxHp = maxHp;
    }

    // A boss that was hurt and is suddenly back at full health (or is born again) means the party wiped and the boss reset:
    // the same signs the original ZDPS uses, taken from the boss's own packets instead of waiting for a dungeon-end signal.
    void NoteBossHealth(Monster monster, long hp)
    {
        if (monster.MaxHp <= 0 || monster.Id <= 0 || !_bosses.Contains(monster.Id)) return;
        var share = (double)hp / monster.MaxHp;
        if (share < 0.97)
        {
            monster.Lowest = Math.Min(monster.Lowest, share);
            return;
        }

        if (share >= 0.995 && monster.Lowest < 0.9)
        {
            var was = monster.Lowest;
            monster.Lowest = 1;
            CloseFightByWipe($"boss {monster.Id} is back at full health (it had been down to {was:P0})");
        }
    }

    /// <summary>How long after its signal a fight ends and the meter is cleared (the players can still read the result).</summary>
    internal static readonly TimeSpan EncounterEndDelay = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The one way a fight ends by itself: <see cref="EncounterEndDelay"/> from now, for this reason. Signals that come while an end is waiting change neither the reason nor the time.
    /// What the bosses did so far belongs to this fight: their deaths and wounds end nothing a second time.
    /// </summary>
    void EndFight(EncounterEndKind kind)
    {
        TraceFight("end " + kind + (LiveCombat.EndPending ? " (another one is waiting: ignored)" : ""));
        foreach (var monster in _monsters.Values)
        {
            monster.Closed = monster.Dead;
            monster.Lowest = 1;
        }

        LiveCombat.ScheduleEncounterEnd(EncounterEndDelay, kind);
    }

    /// <summary>The place has fights that end, and someone dealt damage in it.</summary>
    bool Fought => LiveCombat.Encounters && _fighters.Values.Any(fighter => fighter.Damage > 0);

    /// <summary>
    /// The boss was reset (the party wiped). A wipe in a section of ordinary monsters does not count: the party revives there and goes on fighting.
    /// </summary>
    void CloseFightByWipe(string why)
    {
        if (!Fought) return;
        TraceFight("wipe: " + why);
        EndFight(EncounterEndKind.Wipe);
    }

    void NoteMonsterHp(long uuid, long hp)
    {
        var monster = TakeMonster(uuid);
        var before = monster.Hp;
        monster.Hp = hp;
        if (hp > 0)
        {
            NoteBossHealth(monster, hp);
            monster.SeenAlive = true;
            Revive(monster);
            return;
        }

        if (before != 0) TraceBoss("health 0", uuid, monster, before);
        if (before > 0) NoteMonsterDead(uuid, fromHit: false); // one that never had health is not born yet
    }

    void NoteMonsterDead(long uuid, bool fromHit)
    {
        var monster = TakeMonster(uuid);
        if (fromHit) monster.SeenAlive = true;
        if (!monster.SeenAlive) return;
        if (!monster.Dead) TraceBoss("dead", uuid, monster);
        monster.Dead = true;
        EndWhenBossesAreDown();
    }

    /// <summary>
    /// A boss went away alive. It is not fought any more, except where it may only be out of sight: a guild hunt has two bosses far apart. In a raid the bosses share one arena,
    /// so there it is gone whatever the server calls it.
    /// </summary>
    void NoteMonsterGone(long uuid, EDisappearType type)
    {
        if (!_monsters.TryGetValue(uuid, out var monster)) return;
        TraceBoss("gone " + type, uuid, monster);
        if (monster.Dead || !_bosses.Contains(monster.Id)) return;
        if (type == EDisappearType.EdisappearNormal && !_raidScenes.Contains(_sceneId)) return;
        monster.Gone = true;
        if (_fighters.Values.All(fighter => fighter.Dead)) // as told in sight: what the party packets say of someone far away can be a minute old
        {
            // nobody is left standing: this is a wipe, and a boss that died before it is no kill (the wipe itself is told by the boss's reset, as always)
            foreach (var other in _monsters.Values) other.Closed = other.Dead;
            return;
        }

        EndWhenBossesAreDown();
    }

    /// <summary>The fight is won when a boss has died and no other one is left: neither alive in the place nor waiting out of sight.</summary>
    void EndWhenBossesAreDown()
    {
        var bosses = _monsters.Values.Where(monster => monster.SeenAlive && _bosses.Contains(monster.Id)).ToList();
        if (!bosses.Any(boss => boss.Dead && !boss.Closed) || !Fought) return;
        if (bosses.Any(boss => !boss.Dead && !boss.Gone))
        {
            TraceBossesLeft();
            return;
        }

        EndFight(EncounterEndKind.BossKill);
    }

    Monster TakeMonster(long uuid)
    {
        if (!_monsters.TryGetValue(uuid, out var monster))
        {
            monster = new Monster();
            _monsters[uuid] = monster;
        }

        return monster;
    }

}
