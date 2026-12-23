using System;
using System.Collections.Generic;
using StarOverlay.Ingame.Protocol;
using UnityEngine;

namespace StarOverlay.Ingame.Ui;

/// <summary>The agent's object in the game: Unity calls it every frame, the work is in <see cref="AgentLoop"/>.</summary>
public class AgentBehaviour : MonoBehaviour
{
    public AgentBehaviour(IntPtr pointer) : base(pointer)
    {
    }

    internal static AgentBehaviour Instance;
    internal PipeLink Link;
    AgentLoop _loop;
    bool _told;

    void Update()
    {
        try
        {
            if (Link == null) return;
            _loop ??= new AgentLoop(Link);
            _loop.Update();
        }
        catch (Exception e)
        {
            // every part has its own guard: this is only so that nothing can ever reach the game
            if (!_told) Plugin.L.LogError("agent update: " + e);
            _told = true;
        }
    }

    /// <summary>
    /// After the game's own frame work and its animations (they may show its chat parts again or move its input bar): the game's chat is hidden and its bar placed
    /// last, so no frame is drawn with the game's own look in between.
    /// </summary>
    void LateUpdate() => _loop?.LateUpdate();
}

/// <summary>
/// One frame of the agent, on the game's main thread: its parts, then what the pipe thread received. Every part is called by itself (<see cref="PartGuard"/>), so one that fails (a name of the game that is
/// gone after an update, or a trouble of the moment) does not stop the others, the messages and the windows. A failure here must never reach the game.
/// </summary>
internal sealed class AgentLoop
{
    readonly PipeLink _link;
    readonly UiRoot _ui;
    readonly PartGuard _guard;
    List<WindowDto> _pending;
    List<WindowDto> _known; // the windows of the newest snapshot: the next one names those that did not change by their id only
    int _errors;
    float _nextHud;
    bool _shown;

    internal AgentLoop(PipeLink link)
    {
        _link = link;
        _ui = new UiRoot(link);
        _guard = new PartGuard((int)Perf.Slot.Count, (part, e, gone) =>
        {
            if (gone) Plugin.L.LogError("agent: " + (Perf.Slot)part + " is off until the game is started again, a name of the game is gone: " + e.Message);
            else Failed(((Perf.Slot)part).ToString(), e);
        });
    }

    void Failed(string what, Exception e)
    {
        if (_errors++ < 10) Plugin.L.LogError("agent " + what + ": " + e); // a few are logged, then it carries on
    }

    /// <summary>Calls one part (in a development build with the packet viewer on its time is counted too, perf-diag.txt).</summary>
    void Run(Perf.Slot part, Action<AgentLoop> action)
    {
        Perf.Begin(part);
        _guard.Run((int)part, this, action);
        Perf.End(part);
    }

    internal void Update()
    {
        Perf.Begin(Perf.Slot.Update);
        Run(Perf.Slot.Prepare, static _ => StickerLoader.Prepare()); // the client's list of pictures is read from the start (once), not when the first sticker comes
        if (Time.realtimeSinceStartup >= _nextHud)
        {
            _nextHud = Time.realtimeSinceStartup + 0.1f; // ten times a second
            // our windows are drawn only while the game shows its main screen (not on the server selection, not while loading)
            Run(Perf.Slot.Hud, static loop => loop._shown = GameChatUi.MainScreenShown());
            Run(Perf.Slot.Visible, static loop => loop._ui.SetVisible(loop._shown));
            Run(Perf.Slot.Shown, static loop =>
            {
                TableDump.Visible = loop._shown;
                Presets.PresetBridge.Shown(loop._shown);
                Collect.CollectBridge.Shown(loop._shown);
            });
        }

        Run(Perf.Slot.TableDump, static _ => TableDump.Tick());
        Run(Perf.Slot.Repeat, static _ => Skills.HeldSkillRepeater.Tick());
        Run(Perf.Slot.Spec, static loop => Skills.PlayerSpecWatch.Tick(loop._link));
        Run(Perf.Slot.Preset, static _ => Presets.PresetBridge.Tick());
        Run(Perf.Slot.Party, static _ => Party.PartyBridge.Tick());
        Run(Perf.Slot.Target, static _ => Targeting.TargetAssistBridge.Tick());
        Run(Perf.Slot.Images, static _ => GameImages.Poll());
        Run(Perf.Slot.UiTick, static loop => loop._ui.Tick());
        Run(Perf.Slot.LiveView, static loop => LiveView.Tick(loop._ui, loop._shown));
        Run(Perf.Slot.Sticker, static _ => StickerCache.Poll());
        Run(Perf.Slot.TabIcons, static _ => TabIcons.Poll());
        Run(Perf.Slot.BuffBar, static _ => GameBuffBar.Poll());
        Run(Perf.Slot.CardSeeker, static _ => CardSeeker.Poll());

        Perf.Begin(Perf.Slot.Messages);
        var budget = 20;
        while (budget-- > 0 && _link.TryDequeue(out var message))
        {
            // each message by itself, and never switched off: they come only when something changed, and a plugin must still be told that it is off
            try
            {
                Handle(message);
            }
            catch (Exception e)
            {
                Failed("message " + message.T, e);
            }
        }

        Perf.End(Perf.Slot.Messages);
        if (_pending != null)
            Run(Perf.Slot.UiApply, static loop =>
            {
                var windows = loop._pending;
                loop._pending = null;
                loop._ui.Apply(windows, true);
            });

        Run(Perf.Slot.ChatStore, static loop => ChatStore.Tick(loop._link));
        Run(Perf.Slot.RowStore, static loop => RowStore.Tick(loop._link));
        Perf.End(Perf.Slot.Update);
        Perf.Frame();
    }

    internal void LateUpdate()
    {
        Perf.Begin(Perf.Slot.LateUpdate);
        Run(Perf.Slot.ChatInput, static _ => GameChatInput.Poll());
        Run(Perf.Slot.ItemCard, static _ => ItemCardMover.Poll()); // after the game made the card in its Update: placed in the frame it is first drawn (it returns at once unless a link was just clicked)
        Perf.End(Perf.Slot.LateUpdate);
    }

    void Handle(Envelope message)
    {
        if (message.T == MessageType.Ui && message.Windows != null) _pending = _known = ProtocolJson.Resolve(message.Windows, _known); // only the newest is drawn
        else if (message.T == MessageType.Chat && message.Chat != null) ChatStore.Apply(message.Chat, _link); // every one, in order (each builds on the one before)
        else if (message.T == MessageType.Rows && message.Rows != null) RowStore.Apply(message.Rows, _link); // the same: the rows of a list sent by changes
        else if (message.T == MessageType.Assets && message.Root != null) _ui.AssetsRoot = message.Root;
        else if (message.T == MessageType.Records) _ui.OnRecords(message.Window, message.Records);
        else if (message.T == MessageType.Record) _ui.OnRecord(message.Window, message.Record);
        else if (message.T == MessageType.Tables && message.Root != null) TableDump.Request(_link, message.Root);
        else if (message.T == MessageType.State && message.State != null) ApplyState(message.State);
        else if (message.T == MessageType.Call && message.Call != null) GameCommands.Run(message.Call, _link);
        else if (message.T == MessageType.Err) Plugin.L.LogWarning("service: " + message.Error);
    }

    /// <summary>One part takes a state; when it fails the other parts that take the same state still get it.</summary>
    void Give<T>(string what, T state, Action<T, PipeLink> take)
    {
        try
        {
            take(state, _link);
        }
        catch (Exception e)
        {
            Failed("state " + what, e);
        }
    }

    /// <summary>The newest state of one of our plugin parts: handed to the part it belongs to (an unknown key or a state that cannot be read is skipped).</summary>
    void ApplyState(StateDto state)
    {
        switch (state.Key)
        {
            case StateKey.Repeat when ProtocolJson.ReadState<RepeatDto>(state) is { } repeat:
                Give("repeat", repeat, static (dto, link) => Skills.HeldSkillRepeater.Apply(dto, link));
                Give("spec", repeat, static (_, _) => Skills.PlayerSpecWatch.Resend());
                break;
            case StateKey.Preset when ProtocolJson.ReadState<PresetDto>(state) is { } preset:
                Give("preset", preset, static (dto, link) => Presets.PresetBridge.Apply(dto, link));
                break;
            case StateKey.Party when ProtocolJson.ReadState<PartyDto>(state) is { } party:
                Give("party", party, static (dto, link) => Party.PartyBridge.Apply(dto, link));
                break;
            case StateKey.Target when ProtocolJson.ReadState<TargetDto>(state) is { } target:
                Give("target", target, static (dto, link) => Targeting.TargetAssistBridge.Apply(dto, link));
                Give("forms", target, static (dto, _) => Skills.CombatForms.Apply(dto)); // its skill forms and "공중 반격 후속 끄기"
                Give("presses", target, static (dto, link) => Skills.HeldSkillRepeater.ReportPresses(dto.Active, link)); // its list of skills pressed lately
                break;
            case StateKey.DevLog when ProtocolJson.ReadState<DevLogDto>(state) is { } devLog:
                StickerCache.DevLogActive = devLog.Active; // development build: the logs are written only while the packet viewer is on
                break;
        }
    }
}
