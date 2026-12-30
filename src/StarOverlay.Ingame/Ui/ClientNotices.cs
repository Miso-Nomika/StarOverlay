using System;
using StarOverlay.Ingame.Protocol;
using UnityEngine;

namespace StarOverlay.Ingame.Ui;

/// <summary>
/// The notices the game makes itself (the guild hunt or a world boss opens ...) come with no packet: its Lua puts them into its chat with
/// chat_main_vm.addTipsByConfigId(configId, clear, values). While our chat is in use that function is wrapped: each call is handed on to the service, then the
/// game's own function runs as always. Nothing runs between two notices. Lua reaches this side by writing the notice into the name of an object of ours and
/// switching it on (<see cref="ClientNoticeWatch"/>).
/// </summary>
static class ClientNotices
{
    const string ObjectName = "StarOverlayNotice";
    static GameObject _node;
    static bool _on, _failed;

    /// <summary>Whether our chat window is there (a folded one too). Off: the game gets its own function back.</summary>
    internal static void Use(bool on)
    {
        if (on == _on) return;
        _on = on;
        if (!on) Run(Remove);
        else if (GameChatUi.FindChat() != null) Install();
    }

    /// <summary>The game made its chat (its code is loaded then; after a new login it may be loaded anew): wrapped once, a second time changes nothing.</summary>
    internal static void Install()
    {
        if (!_on || _failed) return;
        try
        {
            if (_node == null)
            {
                Il2CppInterop.Runtime.Injection.ClassInjector.RegisterTypeInIl2Cpp<ClientNoticeWatch>();
                _node = new GameObject(ObjectName);
                UnityEngine.Object.DontDestroyOnLoad(_node);
                _node.hideFlags = HideFlags.HideAndDontSave;
                _node.AddComponent<ClientNoticeWatch>();
            }
        }
        catch (Exception e)
        {
            _failed = true; // only this part stays off
            Plugin.L.LogWarning("client notices: " + e.Message);
            return;
        }

        _node.name = ObjectName;
        _node.SetActive(true); // only an object that is on can be found by its name
        Run(Wrap);
        _node.SetActive(false);
    }

    /// <summary>One notice of the game ("number", then a line "gap=value" for each value): to the service.</summary>
    internal static void Took(string notice)
    {
        if (!_on || notice.Length == 0 || !char.IsDigit(notice[0])) return;
        AgentBehaviour.Instance?.Link?.Send(new Envelope { T = MessageType.Cmd, Cmd = new CommandDto { Window = "chat", Action = CommandAction.ClientNotice, Value = notice } });
    }

    static void Run(string script)
    {
        try
        {
            GameLua.Execute(script);
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning("client notices: " + e.Message); // the game's own function is untouched; tried again when the game makes its chat the next time
        }
    }

    // what goes wrong on our side stays in the pcall; a function that is not there (renamed by an update) is left alone
    const string Wrap = @"
local vm = package.loaded['ui.view_model.chat_main_vm']
if not vm or type(vm.addTipsByConfigId) ~= 'function' then return end
local mine = vm.__starOverlayTips
if mine then
  mine.node = UnityEngine.GameObject.Find('" + ObjectName + @"')
  if vm.addTipsByConfigId == mine.wrapper then return end
  mine.node = nil
end
mine = { node = UnityEngine.GameObject.Find('" + ObjectName + @"'), original = vm.addTipsByConfigId }
if not mine.node then return end
local function tell(id, values)
  local lines = { tostring(id) }
  if type(values) == 'table' then
    for key, value in pairs(values) do
      if type(value) == 'table' then
        for inner, one in pairs(value) do
          lines[#lines + 1] = (type(inner) == 'number' and key .. '[' .. inner .. ']' or key .. '.' .. tostring(inner)) .. '=' .. tostring(one):gsub('\n', ' ')
        end
      else
        lines[#lines + 1] = tostring(key) .. '=' .. tostring(value):gsub('\n', ' ')
      end
    end
  end
  mine.node.name = table.concat(lines, '\n')
  mine.node:SetActive(true)
  mine.node:SetActive(false)
end
mine.wrapper = function(id, clear, values, ...)
  if mine.node then pcall(tell, id, values) end
  return mine.original(id, clear, values, ...)
end
vm.__starOverlayTips = mine
vm.addTipsByConfigId = mine.wrapper
";

    // when someone else wrapped the function after us, ours stays inside theirs and only hands the call on
    const string Remove = @"
local vm = package.loaded['ui.view_model.chat_main_vm']
local mine = vm and vm.__starOverlayTips
if not mine then return end
mine.node = nil
if vm.addTipsByConfigId == mine.wrapper then
  vm.addTipsByConfigId = mine.original
  vm.__starOverlayTips = nil
end
";
}

/// <summary>Sits on the object the game's Lua switches on for each notice (<see cref="ClientNotices"/>); its name is the notice.</summary>
public class ClientNoticeWatch : MonoBehaviour
{
    public ClientNoticeWatch(IntPtr pointer) : base(pointer)
    {
    }

    void OnEnable()
    {
        try
        {
            ClientNotices.Took(gameObject.name ?? "");
        }
        catch (Exception e)
        {
            Plugin.L.LogWarning("client notice: " + e.Message);
        }
    }
}
