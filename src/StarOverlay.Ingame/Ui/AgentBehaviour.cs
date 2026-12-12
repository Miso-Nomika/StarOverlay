using System;
using System.Collections.Generic;
using StarOverlay.Ingame.Protocol;
using UnityEngine;

namespace StarOverlay.Ingame.Ui;

/// <summary>Runs on the game's main thread: takes what the pipe thread received and draws it.</summary>
public class AgentBehaviour : MonoBehaviour
{
    public AgentBehaviour(IntPtr pointer) : base(pointer)
    {
    }

    internal static AgentBehaviour Instance;
    internal PipeLink Link;

    UiRoot _ui;
    List<WindowDto> _pending;
    int _errors;
    float _nextHud;
    bool _shown;

    void Update()
    {
        try
        {
            if (Link == null) return;
            _ui ??= new UiRoot(Link);
            StickerLoader.Prepare(); // the client's list of pictures is read from the start (once), not when the first sticker comes
            if (Time.realtimeSinceStartup >= _nextHud)
            {
                _nextHud = Time.realtimeSinceStartup + 0.1f; // ten times a second
                // our windows are drawn only while the game shows its main screen (not on the server selection, not while loading)
                var shown = GameChatUi.MainScreenShown();
                _ui.SetVisible(shown);
                _shown = shown;
                TableDump.Visible = shown;
                Presets.PresetBridge.Shown(shown);
                Collect.CollectBridge.Shown(shown);
            }

            TableDump.Tick();
            Skills.HeldSkillRepeater.Tick();
            Skills.PlayerSpecWatch.Tick(Link);
            Presets.PresetBridge.Tick();
            Party.PartyBridge.Tick();
            Targeting.TargetAssistBridge.Tick();
            GameImages.Poll();
            _ui.Tick();
            LiveView.Tick(_ui, _shown);
            GameChatInput.Poll();
            StickerCache.Poll();
            ItemCardMover.Poll();
            TabIcons.Poll();
            GameBuffBar.Poll();
            CardSeeker.Poll();

            var budget = 20;
            while (budget-- > 0 && Link.TryDequeue(out var message))
            {
                if (message.T == MessageType.Ui && message.Windows != null) _pending = message.Windows; // only the newest matters
                else if (message.T == MessageType.Chat && message.Chat != null) ChatStore.Apply(message.Chat, Link); // every one, in order (each builds on the one before)
                else if (message.T == MessageType.Rows && message.Rows != null) RowStore.Apply(message.Rows, Link); // the same: the rows of a list sent by changes
                else if (message.T == MessageType.Assets && message.Root != null) _ui.AssetsRoot = message.Root;
                else if (message.T == MessageType.Records) _ui.OnRecords(message.Window, message.Records);
                else if (message.T == MessageType.Record) _ui.OnRecord(message.Window, message.Record);
                else if (message.T == MessageType.Tables && message.Root != null) TableDump.Request(Link, message.Root);
                else if (message.T == MessageType.State && message.State != null) ApplyState(message.State);
                else if (message.T == MessageType.Call && message.Call != null) GameCommands.Run(message.Call, Link);
                else if (message.T == MessageType.Err) Plugin.L.LogWarning("service: " + message.Error);
            }

            if (_pending != null)
            {
                var windows = _pending;
                _pending = null;
                _ui.Apply(windows);
            }

            ChatStore.Tick(Link);
            RowStore.Tick(Link);

        }
        catch (Exception e)
        {
            // a failure here must not reach the game; log a few and carry on
            if (_errors++ < 10) Plugin.L.LogError("agent update: " + e);
        }
    }

    /// <summary>The newest state of one of our plugin parts: handed to the part it belongs to (an unknown key or a state that cannot be read is skipped).</summary>
    void ApplyState(StateDto state)
    {
        switch (state.Key)
        {
            case StateKey.Repeat when ProtocolJson.ReadState<RepeatDto>(state) is { } repeat:
                Skills.HeldSkillRepeater.Apply(repeat, Link);
                Skills.PlayerSpecWatch.Resend();
                break;
            case StateKey.Preset when ProtocolJson.ReadState<PresetDto>(state) is { } preset:
                Presets.PresetBridge.Apply(preset, Link);
                break;
            case StateKey.Party when ProtocolJson.ReadState<PartyDto>(state) is { } party:
                Party.PartyBridge.Apply(party, Link);
                break;
            case StateKey.Target when ProtocolJson.ReadState<TargetDto>(state) is { } target:
                Targeting.TargetAssistBridge.Apply(target, Link);
                Skills.CombatForms.Apply(target); // its skill forms and "공중 반격 후속 끄기"
                Skills.HeldSkillRepeater.ReportPresses(target.Active, Link); // its list of skills pressed lately
                break;
            case StateKey.DevLog when ProtocolJson.ReadState<DevLogDto>(state) is { } devLog:
                StickerCache.DevLogActive = devLog.Active; // development build: the logs are written only while the packet viewer is on
                break;
        }
    }
}
