#if DEV_TOOLS
using BPSR_ZDPSLib;
using Google.Protobuf;
using StarOverlay.Framework;
using Zproto;
using Fast = Zproto.TeamMemberFastSyncData;
using TeamNtf = BPSR_ZDPSLib.ServiceMethods.GrpcTeamNtf;
using WorldCall = BPSR_ZDPSLib.ServiceMethods.WorldProxy;
#endif

namespace StarOverlay.Game;

/// <summary>
/// Development builds only, while the packet viewer is on (scene-diag.txt, lines "party"): how well does the server tell the death of a party member who is out of sight? It sends the health and the state of the
/// members (TeamMemberFastSyncData) with the member update, when a team is joined and in the answer to the team query; the game's party list uses only the health. One line when the state or the
/// health (0 or not) of a member changes and when a member comes into sight or leaves it, next to the "life" lines of the same person; and one line for every message with a health or a state in it, to see how often they come. Nothing here decides who is dead (NoteTeamMembers does).
/// </summary>
public sealed partial class GameCapture
{
    // without DEV_TOOLS these have no body, and the compiler drops them with every call to them
    /// <summary>A player came into sight or left it.</summary>
    partial void TraceView(long uuid, bool inView);

    /// <summary>Another place: nobody is in sight yet.</summary>
    partial void TraceViewReset();

    /// <summary>A message with the party members came, and is already applied.</summary>
    partial void TraceTeam(string via, ReadOnlySpan<byte> payload);

#if DEV_TOOLS
    const int TeamTraceLimit = 2000;
    const int TeamTraceMotionLimit = 700; // the states of a living member (jump, skill) change all the time: they leave room for the deaths
    const int TeamTraceArrivedLimit = 500;

    sealed class TeamTrace
    {
        public bool HasHp, HasMaxHp, HasState, HasScene;
        public long Hp, MaxHp;
        public int State, Scene;
        public bool Vital; // the health or the state was in a message
        public string Via = "";

        /// <summary>The health as the message had it: above 0, 0, or not there.</summary>
        public char Health => !HasHp ? '-' : Hp > 0 ? '+' : '0';
    }

    readonly Dictionary<long, TeamTrace> _teamTraces = [];
    readonly Dictionary<long, bool> _inView = []; // by character id; one that is not in it was never seen coming or going
    int _teamTraceLines;
    int _teamMotionLines;
    int _teamArrivedLines;
    int _placesOnly;
    readonly List<string> _arrived = []; // the members with a health or a state in the message being read

    partial void TraceView(long uuid, bool inView)
    {
        var charId = uuid >> 16;
        if (_inView.TryGetValue(charId, out var before) && before == inView) return;
        _inView[charId] = inView;
        if (PacketDebug.Active && _teamTraces.TryGetValue(charId, out var trace)) WriteTeam(charId, trace, inView ? "into-sight" : "out-of-sight", motion: false);
    }

    partial void TraceViewReset() => _inView.Clear();

    void RegisterTeamDiag(NetCap cap)
    {
        // whom it names and when it comes is not known yet: would it tell the revival of someone far away sooner?
        cap.RegisterWorldNotifyHandler(BPSR_ZDPSLib.ServiceMethods.WorldNtf.NotifyReviveUser, (payload, _) =>
        {
            if (!PacketDebug.Active) return;
            try
            {
                var charId = WorldNtf.Types.NotifyReviveUser.Parser.ParseFrom(payload).VActorUuid >> 16;
                lock (_gate)
                {
                    if (_teamTraceLines++ < TeamTraceLimit) WriteScene($"party revive-notify {Anonymous(charId)}{(charId == _self >> 16 ? " (me)" : "")} sight={SightOf(charId)} meter={MeterOf(charId)}");
                }
            }
            catch (Exception ex)
            {
                WriteScene($"party revive-notify unreadable: {ex.GetType().Name}");
            }
        });
    }

    /// <summary>Reads the members out of the raw message: the parsed one cannot tell a 0 that was sent from a value that was not.</summary>
    partial void TraceTeam(string via, ReadOnlySpan<byte> payload)
    {
        if (!PacketDebug.Active) return;
        try
        {
            var bytes = payload.ToArray();
            lock (_gate)
            {
                _arrived.Clear();
                if (via == "update")
                {
                    foreach (var body in Fields(bytes, GrpcTeamNtf.Types.NoticeUpdateTeamMemberInfo.VRequestFieldNumber))
                    foreach (var member in Fields(body, NoticeUpdateTeamMemberInfoRequest.TeamMemberSyncDatasFieldNumber))
                        NoteTeamFast(via, 0, member);
                    WriteArrived(via);
                    return;
                }

                var (outer, inner) = via == "join"
                    ? (GrpcTeamNtf.Types.NotifyJoinTeam.VRequestFieldNumber, NotifyJoinTeamRequest.MemberSyncDatasFieldNumber)
                    : (World.Types.GetTeamInfo_Ret.RetFieldNumber, GetTeamInfoReply.MemberFastSyncDataFieldNumber);
                foreach (var body in Fields(bytes, outer))
                foreach (var entry in Fields(body, inner)) // a map: 1 the character id, 2 the member
                {
                    var key = new CodedInputStream(entry);
                    var charId = key.ReadTag() == 8 ? key.ReadInt64() : 0;
                    foreach (var member in Fields(entry, 2)) NoteTeamFast(via, charId, member);
                }

                WriteArrived(via);
            }
        }
        catch (Exception ex)
        {
            WriteScene($"party {via} unreadable: {ex.GetType().Name}");
        }
    }

    /// <summary>One line for a message, whatever it changed; those with places only are counted for the next line.</summary>
    void WriteArrived(string via)
    {
        if (_arrived.Count == 0)
        {
            _placesOnly++;
            return;
        }

        if (_teamTraceLines >= TeamTraceLimit || _teamArrivedLines >= TeamTraceArrivedLimit) return;
        _teamTraceLines++;
        _teamArrivedLines++;
        WriteScene($"party arrived via={via} places-only-before={_placesOnly}: {string.Join(", ", _arrived)}");
        _placesOnly = 0;
    }

    static List<byte[]> Fields(byte[] message, int number)
    {
        var found = new List<byte[]>();
        var input = new CodedInputStream(message);
        while (input.ReadTag() is var tag and not 0)
        {
            if (tag == WireFormat.MakeTag(number, WireFormat.WireType.LengthDelimited)) found.Add(input.ReadBytes().ToByteArray());
            else input.SkipLastField();
        }

        return found;
    }

    void NoteTeamFast(string via, long charId, byte[] member)
    {
        var data = Fast.Parser.ParseFrom(member);
        if (data.CharId != 0) charId = data.CharId;
        if (charId == 0) return;
        var sent = new HashSet<int>();
        var input = new CodedInputStream(member);
        while (input.ReadTag() is var tag and not 0)
        {
            sent.Add(WireFormat.GetTagFieldNumber(tag));
            input.SkipLastField();
        }

        var first = !_teamTraces.TryGetValue(charId, out var trace);
        if (first) _teamTraces[charId] = trace = new TeamTrace();
        if (sent.Contains(Fast.SceneIdFieldNumber)) (trace!.HasScene, trace.Scene) = (true, data.SceneId);
        // a message with neither health nor state only tells where the member is
        var vital = sent.Contains(Fast.HpFieldNumber) || sent.Contains(Fast.MaxHpFieldNumber) || sent.Contains(Fast.StateFieldNumber);
        if (vital)
            _arrived.Add($"{Anonymous(charId)} hp={(sent.Contains(Fast.HpFieldNumber) ? data.Hp > 0 ? "yes" : "0" : "(none)")} state={(sent.Contains(Fast.StateFieldNumber) ? data.State : "(none)")}");
        if (!vital && !first) return;

        var before = (trace!.HasState, trace.State, trace.Health, trace.Vital);
        trace.Vital |= vital;
        (trace.HasHp, trace.Hp) = (sent.Contains(Fast.HpFieldNumber), data.Hp);
        (trace.HasMaxHp, trace.MaxHp) = (sent.Contains(Fast.MaxHpFieldNumber), data.MaxHp);
        (trace.HasState, trace.State) = (sent.Contains(Fast.StateFieldNumber), data.State);
        trace.Via = via;
        if (first || !before.Vital)
        {
            WriteTeam(charId, trace, "first(fields " + string.Join(",", sent.Order()) + ")", motion: false);
            return;
        }

        var health = before.Health != trace.Health;
        var state = before.HasState != trace.HasState || before.State != trace.State;
        if (!health && !state) return;
        var about = health || AboutDeath(before.State) || AboutDeath(trace.State);
        WriteTeam(charId, trace, (health ? "health" : "") + (health && state ? "+" : "") + (state ? "state" : ""), motion: !about);
    }

    static bool AboutDeath(int state) => state is (int)EActorState.ActorStateDead or (int)EActorState.ActorStateResurrection;

    void WriteTeam(long charId, TeamTrace trace, string why, bool motion)
    {
        if (_teamTraceLines >= TeamTraceLimit || (motion && _teamMotionLines >= TeamTraceMotionLimit)) return;
        _teamTraceLines++;
        if (motion) _teamMotionLines++;
        var place = !trace.HasScene ? "?" : trace.Scene == _sceneId ? "same" : "other";
        WriteScene($"party {Anonymous(charId)}{(charId == _self >> 16 ? " (me)" : "")} {why} via={trace.Via} hp={(trace.HasHp ? trace.Hp : "(none)")} maxHp={(trace.HasMaxHp ? trace.MaxHp : "(none)")}"
            + $" state={(trace.HasState ? (EActorState)trace.State + "/" + trace.State : "(none)")} place={place} sight={SightOf(charId)} meter={MeterOf(charId)}");
    }

    string SightOf(long charId) =>
        charId == _self >> 16 || (_inView.TryGetValue(charId, out var seen) && seen) ? "in" : _inView.ContainsKey(charId) ? "out" : "never-seen";

    string MeterOf(long charId)
    {
        foreach (var pair in _fighters)
            if (pair.Key >> 16 == charId && IsPlayer(pair.Key)) return pair.Value.ShownDead ? "dead" : "alive";
        return "unknown";
    }
#endif
}
