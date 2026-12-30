#if DEV_TOOLS
using BPSR_ZDPSLib;
using StarOverlay.Framework;
using Zproto;
using ActivityNtf = BPSR_ZDPSLib.ServiceMethods.WorldActivityNtf;
using WorldCall = BPSR_ZDPSLib.ServiceMethods.WorldProxy;

namespace StarOverlay.Game;

// Development build only: records what the client sends to the server (see PacketDebug).
public sealed partial class GameCapture
{
    void RegisterPacketDebug(NetCap cap)
    {
        cap.RegisterUnhandledHandler(OnClientNotify);
        cap.RegisterUnhandledProxyHandler(OnClientCall);
        RegisterTeamDiag(cap); // 파티원의 체력과 상태: is the death of one out of sight told (scene-diag.txt)
    }

    // the client's own notifies (UseSkill, ClientTargetChange, SetAiming, NewMove ...) are the WorldActivityNtf service; every other service is the server talking to the client
    static void OnClientNotify(NotifyId id, ReadOnlySpan<byte> payload, ExtraPacketData extra)
    {
        if (!PacketDebug.Active || id.ServiceId != (ulong)EServiceId.WorldActivityNtf) return; // the development logs (and their parsing) only while the packet viewer is on
        var name = Enum.IsDefined(typeof(ActivityNtf), (int)id.MethodId) ? ((ActivityNtf)id.MethodId).ToString() : "알 수 없음(0x" + id.MethodId.ToString("X") + ")";
        var detail = "";
        try
        {
            if (id.MethodId == (uint)ActivityNtf.UseSkill)
            {
                var p = WorldCsharp.Types.UseSkill.Parser.ParseFrom(payload).Param;
                detail = $"스킬 {p.Skillid} · 목표 {p.TargetUuid} · 목표위치 {p.TargetPos} · 내위치 {p.CurPos}";
                Diag("UseSkill " + p);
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
        if (id.ServiceId == (uint)EProxyServiceId.World && id.MethodId == (uint)WorldCall.UseSlot)
        {
            try
            {
                var request = UseSlotRequest.Parser.ParseFrom(Unwrap(payload));
                Diag($"UseSlot slot {request.SlotId} {DescribeExtra(request.ExtraData.ToByteArray())}");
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
        if (fields.All(field => field.StartsWith("varAll", StringComparison.Ordinal))) return; // hundreds of these in some dungeons used up the lines before the goals of a later place came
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
