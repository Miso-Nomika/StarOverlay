#if DEV_TOOLS
using BPSR_ZDPSLib;
using StarOverlay.Framework;
using Zproto;
using ActivityNtf = BPSR_ZDPSLib.ServiceMethods.WorldActivityNtf;
using WorldCall = BPSR_ZDPSLib.ServiceMethods.WorldProxy;
using WorldNtfId = BPSR_ZDPSLib.ServiceMethods.WorldNtf;

namespace StarOverlay.Game;

// Development build only: records what the client sends to the server (see PacketDebug).
public sealed partial class GameCapture
{
    void RegisterPacketDebug(NetCap cap)
    {
        cap.RegisterUnhandledHandler(OnClientNotify);
        cap.RegisterUnhandledProxyHandler(OnClientCall);
        RegisterCollectDiag(cap); // 수집품: what an interaction call carries and what the server answers (scene-diag.txt)
        // what the server says about the stages of a skill (찰나 진단: does the server pick the next stage?)
        cap.RegisterWorldNotifyHandler(WorldNtfId.SyncServerSkillStageEnd, (payload, _) => FlashServer("server: SyncServerSkillStageEnd", WorldNtfCsharp.Types.SyncServerSkillStageEnd.Parser, payload));
        cap.RegisterWorldNotifyHandler(WorldNtfId.SyncServerSkillEnd, (payload, _) => FlashServer("server: SyncServerSkillEnd", WorldNtfCsharp.Types.SyncServerSkillEnd.Parser, payload));
        cap.RegisterWorldNotifyHandler(WorldNtfId.SyncClientUseSkill, (payload, _) => FlashServer("server: SyncClientUseSkill", WorldNtfCsharp.Types.SyncClientUseSkill.Parser, payload));
    }

    // 찰나 진단: the skill uuids of my recent uses of 찰나 (1424) and when the last one was sent; the stage messages of those uuids (and every server stage message for 3 s after a use) go to tornado-diag.txt
    static readonly HashSet<int> FlashUuids = [];
    static long _flashSentAt;
    const int FlashSkillId = 1424;

    static bool FlashRecent => Environment.TickCount64 - Volatile.Read(ref _flashSentAt) < 3000;

    static void FlashServer(string name, Google.Protobuf.MessageParser parser, ReadOnlySpan<byte> payload)
    {
        if (!PacketDebug.Active || !FlashRecent) return; // the development logs (and their parsing) only while the packet viewer is on
        try
        {
            TornadoWrite($"{name} {parser.ParseFrom(payload.ToArray())}");
        }
        catch (Exception)
        {
            TornadoWrite(name + " (unreadable)");
        }
    }

    /// <summary>The stage messages the client sends (as a notify or as a call): ClientStageEnd (current stage, next stage, condition id, trigger index) and SyncSkillStageTrigger, for the uuid of a 찰나.</summary>
    static void FlashClientStage(uint method, ReadOnlySpan<byte> body, string via)
    {
        if (!PacketDebug.Active) return; // the development logs (and their parsing) only while the packet viewer is on
        try
        {
            if (method == (uint)ActivityNtf.ClientStageEnd)
            {
                var m = WorldCsharp.Types.ClientStageEnd.Parser.ParseFrom(body);
                bool mine;
                lock (FlashUuids) mine = FlashUuids.Contains(m.SkillUuid);
                if (mine || FlashRecent) TornadoWrite($"client: ClientStageEnd ({via}) uuid={m.SkillUuid} {m.CurStageIndex} -> {m.NextStageIndex} condition={m.ConditionId} trigger={m.TriggerIndex} time={m.Time}{(mine ? "" : " (uuid not a 찰나)")}");
            }
            else if (method == (uint)ActivityNtf.SyncSkillStageTrigger)
            {
                var m = WorldCsharp.Types.SyncSkillStageTrigger.Parser.ParseFrom(body);
                bool mine;
                lock (FlashUuids) mine = FlashUuids.Contains(m.SkillUuid);
                if (mine || FlashRecent) TornadoWrite($"client: SyncSkillStageTrigger ({via}) uuid={m.SkillUuid} triggerType={m.TriggerType} time={m.Time}{(mine ? "" : " (uuid not a 찰나)")}");
            }
        }
        catch (Exception)
        {
        }
    }

    // the client's own notifies (UseSkill, ClientTargetChange, SetAiming, NewMove ...) are the WorldActivityNtf service; every other service is the server talking to the client
    static void OnClientNotify(NotifyId id, ReadOnlySpan<byte> payload, ExtraPacketData extra)
    {
        if (!PacketDebug.Active || id.ServiceId != (ulong)EServiceId.WorldActivityNtf) return; // the development logs (and their parsing) only while the packet viewer is on
        if (id.MethodId is (uint)ActivityNtf.ClientStageEnd or (uint)ActivityNtf.SyncSkillStageTrigger) FlashClientStage((uint)id.MethodId, payload, "notify");
        var name = Enum.IsDefined(typeof(ActivityNtf), (int)id.MethodId) ? ((ActivityNtf)id.MethodId).ToString() : "알 수 없음(0x" + id.MethodId.ToString("X") + ")";
        var detail = "";
        try
        {
            if (id.MethodId == (uint)ActivityNtf.UseSkill)
            {
                var p = WorldCsharp.Types.UseSkill.Parser.ParseFrom(payload).Param;
                detail = $"스킬 {p.Skillid} · 목표 {p.TargetUuid} · 목표위치 {p.TargetPos} · 내위치 {p.CurPos}";
                Diag("UseSkill " + p);
                if (p.Skillid == FlashSkillId)
                {
                    lock (FlashUuids)
                    {
                        if (FlashUuids.Count > 200) FlashUuids.Clear();
                        FlashUuids.Add(p.SkillUuid);
                    }

                    Volatile.Write(ref _flashSentAt, Environment.TickCount64);
                    TornadoWrite($"client: UseSkill 찰나 uuid={p.SkillUuid} level={p.SkillLevel} beginTime={p.BeginTime} target={p.TargetUuid}");
                }
            }
            else if (id.MethodId == (uint)ActivityNtf.ClientTargetChange)
            {
                var p = WorldCsharp.Types.ClientTargetChange.Parser.ParseFrom(payload);
                detail = $"스킬 {p.Skillid} · 목표 {p.TargetUuid} · 목표위치 {p.TargetPos} · 내위치 {p.CurPos}";
            }
            else if (id.MethodId == (uint)ActivityNtf.SetAiming)
                detail = "조준 " + WorldCsharp.Types.SetAiming.Parser.ParseFrom(payload).IsAiming;
        }
        catch (Exception)
        {
            detail = "(해석 실패)";
        }

        PacketDebug.Record(name, detail, extra.ArrivalTime);
    }

    static void OnClientCall(ProxyId id, ReadOnlySpan<byte> payload, ExtraPacketData extra)
    {
        if (!PacketDebug.Active) return; // the development logs (and their parsing) only while the packet viewer is on
        if (id.ServiceId == (uint)EProxyServiceId.World && id.MethodId is (uint)WorldCall.ClientStageEnd or (uint)WorldCall.SyncSkillStageTrigger)
        {
            try
            {
                FlashClientStage(id.MethodId == (uint)WorldCall.ClientStageEnd ? (uint)ActivityNtf.ClientStageEnd : (uint)ActivityNtf.SyncSkillStageTrigger, Unwrap(payload), "call");
            }
            catch (Exception)
            {
            }
        }

        if (id.ServiceId == (uint)EProxyServiceId.World && id.MethodId == (uint)WorldCall.UseSlot)
        {
            try
            {
                var body = Unwrap(payload);
                var request = UseSlotRequest.Parser.ParseFrom(body);
                var extraBytes = request.ExtraData.ToByteArray();
                // every field of the extra data (also the ones without a known meaning) and the whole request as bytes, to compare two uses byte by byte
                Diag($"UseSlot slot {request.SlotId} {DescribeExtra(extraBytes)} | fields {DescribeFields(extraBytes)} | request {request} | bytes {Convert.ToHexString(body)}");
            }
            catch (Exception)
            {
            }
        }

        var name = id.ServiceId == (uint)EProxyServiceId.World && Enum.IsDefined(typeof(WorldCall), (int)id.MethodId) ? "호출 " + (WorldCall)id.MethodId : "호출 " + id.ServiceId + "/0x" + id.MethodId.ToString("X");
        PacketDebug.Record(name, CallDetail(id, payload), extra.ArrivalTime);
    }

    /// <summary>The extra data of a slot use as plain numbers (the bytes are a protocol buffer message without a known schema): field 2 (skill number), field 5 (state bits, hex), field 7 (three floats: position, and a fourth: direction).</summary>
    static string DescribeExtra(byte[] data)
    {
        try
        {
            var text = new System.Text.StringBuilder();
            var at = 0;
            while (at < data.Length)
            {
                var key = ReadVarint(data, ref at);
                var field = (int)(key >> 3);
                switch ((int)(key & 7))
                {
                    case 0:
                        var number = ReadVarint(data, ref at);
                        if (field == 2) text.Append($"skill {number} ");
                        else if (field == 5) text.Append($"state 0x{number:X} ");
                        break;
                    case 2:
                        var length = (int)ReadVarint(data, ref at);
                        if (field == 7) text.Append(DescribePosition(data, at, length));
                        at += length;
                        break;
                    case 5:
                        at += 4;
                        break;
                    case 1:
                        at += 8;
                        break;
                    default:
                        return text.ToString().TrimEnd();
                }
            }

            return text.ToString().TrimEnd();
        }
        catch (Exception)
        {
            return "(extra data unreadable)";
        }
    }

    /// <summary>Every field of a protocol buffer message without a schema: "f2=1420 f5=0x490040 f7=[len 20] ..." (varints in decimal and hex, fixed32 as a float, fixed64 as a number, a length-delimited field as its bytes).</summary>
    static string DescribeFields(byte[] data)
    {
        try
        {
            var text = new System.Text.StringBuilder();
            var at = 0;
            while (at < data.Length)
            {
                var key = ReadVarint(data, ref at);
                var field = (int)(key >> 3);
                switch ((int)(key & 7))
                {
                    case 0:
                        var number = ReadVarint(data, ref at);
                        text.Append($"f{field}={number}(0x{number:X}) ");
                        break;
                    case 1:
                        text.Append($"f{field}=i64:{BitConverter.ToInt64(data, at)} ");
                        at += 8;
                        break;
                    case 2:
                        var length = (int)ReadVarint(data, ref at);
                        text.Append($"f{field}=[{Convert.ToHexString(data, at, length)}] ");
                        at += length;
                        break;
                    case 5:
                        text.Append($"f{field}=f32:{BitConverter.ToSingle(data, at):0.###} ");
                        at += 4;
                        break;
                    default:
                        return text + "(unknown wire type)";
                }
            }

            return text.ToString().TrimEnd();
        }
        catch (Exception)
        {
            return "(unreadable)";
        }
    }

    /// <summary>Field 7 is itself a message of four fixed32 floats (fields 1 to 4: position x, y, z and direction).</summary>
    static string DescribePosition(byte[] data, int start, int length)
    {
        var values = new float[5];
        var at = start;
        var end = start + length;
        while (at < end)
        {
            var key = ReadVarint(data, ref at);
            if ((int)(key & 7) != 5) break;
            var field = (int)(key >> 3);
            if (field is >= 1 and <= 4) values[field] = BitConverter.ToSingle(data, at);
            at += 4;
        }

        return $"position ({values[1]:0.00}, {values[2]:0.00}, {values[3]:0.00}) direction {values[4]:0.0} ";
    }

    static ulong ReadVarint(byte[] data, ref int at)
    {
        ulong value = 0;
        for (var shift = 0; ; shift += 7)
        {
            var next = data[at++];
            value |= (ulong)(next & 0x7f) << shift;
            if (next < 0x80) return value;
        }
    }

    /// <summary>Development log of every dungeon goal update the server sends: %LOCALAPPDATA%\StarOverlay	arget-diag.txt (at most 2000 lines per run).</summary>
    static int _targetDiagLines;

    void DiagLine(string text)
    {
        if (!PacketDebug.Active || _targetDiagLines >= 2000) return; // the development logs are written only while the packet viewer is on
        _targetDiagLines++;
        try
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StarOverlay");
            Directory.CreateDirectory(folder);
            File.AppendAllText(Path.Combine(folder, "target-diag.txt"), $"{DateTime.Now:HH:mm:ss.fff} scene={_sceneId} {text}{Environment.NewLine}");
        }
        catch (Exception)
        {
        }
    }

    static string Vars(IEnumerable<(string Name, int Value)> vars) =>
        string.Join(",", vars.Take(12).Select(v => v.Name + "=" + v.Value));

    void DiagDungeonSync(Zproto.DungeonSyncData data)
    {
        if (!PacketDebug.Active) return; // the development logs (and their parsing) only while the packet viewer is on
        if (data == null) { DiagLine("sync null VData"); return; }
        var fields = new List<string>();
        if (data.FlowInfo != null) fields.Add("flow(state=" + data.FlowInfo.State + ",result=" + data.FlowInfo.Result + ")");
        if (data.Target != null) fields.Add("target(" + data.Target.TargetData.Count + ":" + string.Join(",", data.Target.TargetData.Take(8).Select(t => t.Key + "/" + t.Value.TargetId + "/n" + t.Value.Nums + "/c" + t.Value.Complete)) + ")");
        if (data.DungeonScore != null) fields.Add("score(total=" + data.DungeonScore.TotalScore + ",ratio=" + data.DungeonScore.CurRatio + ")");
        if (data.DungeonVar != null) fields.Add("var(" + Vars(data.DungeonVar.DungeonVarData.Select(v => (v.Name, v.Value))) + ")");
        if (data.DungeonVarAll != null) fields.Add("varAll(" + data.DungeonVarAll.DungeonVarAllMap.Count + ")");
        if (data.DungeonPhaseData != null) fields.Add("phase");
        if (data.DungeonEvent != null) fields.Add("event");
        if (data.TimerInfo != null) fields.Add("timer");
        if (data.DungeonSceneInfo != null) fields.Add("sceneInfo(diff=" + data.DungeonSceneInfo.Difficulty + ")");
        if (data.DungeonPioneer != null) fields.Add("pioneer");
        DiagLine("sync " + string.Join(" ", fields));
    }

    void DiagDungeonDirty(BPSR_ZDPSLib.Blobs.DungeonDirtyData d, EStreamType type, int bytes)
    {
        if (!PacketDebug.Active) return; // the development logs (and their parsing) only while the packet viewer is on
        var fields = new List<string>();
        if (d.FlowInfo != null) fields.Add("flow(state=" + d.FlowInfo.State + ",result=" + d.FlowInfo.Result + ")");
        if (d.Target != null) fields.Add("target(" + (d.Target.TargetData?.Count ?? -1) + ":" + string.Join(",", (d.Target.TargetData ?? []).Take(8).Select(t => t.Key + "/" + t.Value.TargetId + "/n" + t.Value.Nums + "/c" + t.Value.Complete)) + ")");
        if (d.Score != null) fields.Add("score(total=" + d.Score.TotalScore + ",ratio=" + d.Score.CurRatio + ")");
        if (d.DungeonVar != null) fields.Add("var(" + Vars((d.DungeonVar.Data ?? []).Select(v => (v.Name, v.Value))) + ")");
        if (d.DungeonVarAll != null) fields.Add("varAll(" + (d.DungeonVarAll.DungeonVarAllMap?.Count ?? -1) + ")");
        if (d.DungeonEvent != null) fields.Add("event");
        if (d.TimerInfo != null) fields.Add("timer");
        if (d.DungeonPioneer != null) fields.Add("pioneer");
        if (d.Damage != null) fields.Add("damage");
        if (d.PlayerList != null) fields.Add("players");
        DiagLine($"dirty type={type} bytes={bytes} " + string.Join(" ", fields));
    }

    void DiagTarget(int key, int targetId, int nums, int complete, bool live, string why)
    {
        if (!PacketDebug.Active || _targetDiagLines >= 2000) return;
        _targetDiagLines++;
        try
        {
            bool inSurvey, extreme, master, guild, fought;
            lock (_gate)
            {
                inSurvey = _surveyTargets.Contains(targetId > 0 ? targetId : key);
                extreme = _extremeHardScenes.Contains(_sceneId);
                master = _masterScenes.Contains(_sceneId);
                guild = _guildHuntScenes.Contains(_sceneId);
                fought = _fighters.Values.Any(fighter => fighter.Damage > 0);
            }

            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StarOverlay");
            Directory.CreateDirectory(folder);
            File.AppendAllText(Path.Combine(folder, "target-diag.txt"),
                $"{DateTime.Now:HH:mm:ss.fff} scene={_sceneId} key={key} targetId={targetId} nums={nums} complete={complete} live={live} survey={inSurvey} extremeHard={extreme} master={master} guild={guild} fought={fought} surveyCount={_surveyTargets.Count} -> {why}{Environment.NewLine}");
        }
        catch (Exception)
        {
        }
    }

    // the skill ids (OwnerId of a hit = TypeEnum of DamageAttrTable) of the damage ids 찰나 114240101/114240102, 찰나 연격 11499040101, 토네이도 11499030102/314050100, 대형 토네이도 11499080101
    static readonly Dictionary<int, string> TornadoSkills = new()
    {
        [1424] = "찰나",
        [149904] = "찰나 연격",
        [149903] = "토네이도",
        [140501] = "토네이도(314050100)",
        [149908] = "대형 토네이도",
    };

    static int _tornadoLines;

    /// <summary>
    /// Development log of my own hits of 찰나 and the tornadoes (to see which stage of 찰나 makes a tornado): %LOCALAPPDATA%\StarOverlay\tornado-diag.txt, one line per hit, at most 3000 lines per run.
    /// The attacker uuid is written apart from mine, so a hit of a summoned entity (the tornado itself) shows as such.
    /// </summary>
    void DiagTornado(SyncDamageInfo hit, long target, long attacker)
    {
        if (!PacketDebug.Active) return; // the development logs (and their parsing) only while the packet viewer is on
        if (!TornadoSkills.TryGetValue(hit.OwnerId, out var name)) return;
        var self = Volatile.Read(ref _self);
        if (self == 0 || attacker != self) return;
        var amount = hit.Value != 0 ? hit.Value : hit.LuckyValue;
        var source = hit.AttackerUuid == self ? "me" : "summon " + hit.AttackerUuid;
        TornadoWrite($"hit: {name} skill={hit.OwnerId} level={hit.OwnerLevel} stage={hit.OwnerStage} hitEvent={hit.HitEventId} target={target} damage={amount} hpLessen={hit.HpLessenValue} crit={hit.IsCrit} flag={hit.TypeFlag} miss={hit.IsMiss} type={hit.Type} source={hit.DamageSource} by={source} passive={hit.PassiveUuid} mode={hit.DamageMode}");
    }

    static readonly object TornadoGate = new();

    /// <summary>One line of tornado-diag.txt ("HH:mm:ss.fff [service] text"), at most 3000 per run. The in-game agent appends to the same file ("[game]"), so it is opened shared and a busy file is tried again.</summary>
    static void TornadoWrite(string text)
    {
        lock (TornadoGate)
        {
            if (!PacketDebug.Active || _tornadoLines >= 3000) return;
            _tornadoLines++;
            var bytes = System.Text.Encoding.UTF8.GetBytes($"{DateTime.Now:HH:mm:ss.fff} [service] {text}{Environment.NewLine}");
            for (var attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StarOverlay");
                    Directory.CreateDirectory(folder);
                    using var file = new FileStream(Path.Combine(folder, "tornado-diag.txt"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                    file.Write(bytes);
                    return;
                }
                catch (IOException)
                {
                    Thread.Sleep(2);
                }
                catch (Exception)
                {
                    return;
                }
            }
        }
    }

    static int _diagLines;

    /// <summary>Development log of what the client sends when a skill is used (UseSkill with the position, UseSlot): %LOCALAPPDATA%\StarOverlay\packet-diag.txt, at most 3000 lines per run of the service.</summary>
    static void Diag(string text)
    {
        if (!PacketDebug.Active || _diagLines >= 3000) return;
        _diagLines++;
        try
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StarOverlay");
            Directory.CreateDirectory(folder);
            File.AppendAllText(Path.Combine(folder, "packet-diag.txt"), $"{DateTime.Now:HH:mm:ss.fff} {text}{Environment.NewLine}");
        }
        catch (Exception)
        {
        }
    }

    // what the calls that carry a skill or a target say, in one short line each: the press of a skill key, and the hits the client reports as "skill -> monsters"; the others have no detail
    static string CallDetail(ProxyId id, ReadOnlySpan<byte> payload)
    {
        if (id.ServiceId != (uint)EProxyServiceId.World) return "";
        try
        {
            if (id.MethodId == (uint)WorldCall.UseSlot) return "스킬 키 슬롯 " + UseSlotRequest.Parser.ParseFrom(Unwrap(payload)).SlotId;
            if (id.MethodId == (uint)WorldCall.SyncHitInfo)
            {
                var hits = WorldCsharp.Types.SyncHitInfo.Parser.ParseFrom(Unwrap(payload)).HitInfos;
                if (hits.Count == 0) return "";
                return "스킬 " + hits[0].Id + " → 몬스터 " + string.Join(", ", hits.Select(hit => hit.TargetUuid).Distinct());
            }
        }
        catch (Exception)
        {
            return "(해석 실패)";
        }

        return "";
    }
}
#endif
