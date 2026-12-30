using System;

namespace StarOverlay.Ingame.Ui;

/// <summary>
/// Opens the game's own item card of a linked item in a chat message, with the item's full data (refinements, attributes). The game keeps every message in
/// its chat data per channel (chat_main_data:GetChannelQueueByChannelId); the message is found by its id there, the game builds the message's links as it
/// does for a chat bubble (chat_main_vm.GetShowMsg, whose link registration is held back for that moment) and the click is handed to the game's own
/// chat_main_vm.onClickItemShare. No chat bubble of the game is needed, so it works whichever channel the game's windows show.
/// </summary>
static class ItemLink
{
    /// <summary>Hands the click to the game. Returns false when the message is not in the game's data (any more) or the game refused.</summary>
    internal static bool Open(string channel, long msgId, int itemId)
    {
        var type = ChannelType(channel);
        if (type == 0 || msgId == 0 || itemId <= 0) return false;
        try
        {
            GameLua.Execute(Script.Replace("@TYPE@", type.ToString()).Replace("@MSG@", msgId.ToString()).Replace("@ITEM@", itemId.ToString()));
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// A shared position in a message: the game's map opens at it, through the game's own chat_main_vm.onClickPositionShare(link) with the link the game
    /// builds for the message (type 13, PlaceHolderScenePosition). A shared master mode score opens its window the same way, through onClickMasterDungeonScore(link) (type 12,
    /// PlaceHolderMasterMode); the parent the game hands over as well is not read by that window. <paramref name="ordinal"/> is which link of that kind in the
    /// message (0 = the first).
    /// </summary>
    internal static bool OpenShared(string channel, long msgId, int ordinal, bool master)
    {
        var type = ChannelType(channel);
        if (type == 0 || msgId == 0 || ordinal < 0) return false;
        try
        {
            GameLua.Execute(SharedScript.Replace("@TYPE@", type.ToString()).Replace("@MSG@", msgId.ToString()).Replace("@ORDINAL@", ordinal.ToString())
                .Replace("@KIND@", master ? "12" : "13").Replace("@CLICK@", master ? "onClickMasterDungeonScore" : "onClickPositionShare"));
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// The clickable part of a notice or of any other shared thing ("바로가기", a home, a fishing record ...): the game registers its own click handler for the
    /// message (chat_main_vm.addLinkClick, on the text it draws the message in) and that handler is called with link 1, the only one such a message has. The
    /// text handed over here only takes the handler; nothing is drawn. A notice the game made itself has no message id and is found by its number (<paramref name="notice"/>).
    /// </summary>
    internal static bool OpenOwn(string channel, long msgId, int notice)
    {
        var type = ChannelType(channel);
        if (type == 0 || (msgId == 0 && notice == 0)) return false;
        try
        {
            GameLua.Execute((notice != 0 ? OwnScript.Replace(ByMessage, "entry.NoticeConfigId == " + notice) : OwnScript).Replace("@TYPE@", type.ToString()).Replace("@MSG@", msgId.ToString()));
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // the numbers of the game's E.ChatChannelType for the channel names of the service (LiveChat.ChannelName)
    static int ChannelType(string channel) => channel switch
    {
        "월드" => 1,
        "필드" => 2,
        "파티" => 3,
        "길드" => 4,
        "귓속말" => 5,
        "그룹" => 6,
        "콘텐츠" => 8,
        "초보자" => 9,
        "시스템" => 99,
        _ => 0,
    };

    const string ByMessage = "entry.ChitChatMsg and entry.ChitChatMsg.msgId == @MSG@";

    const string FindMessage = @"
local data = _G.Z.DataMgr.Get('chat_main_data')
local queue = data:GetChannelQueueByChannelId(@TYPE@)
local found
if queue then
  for _, entry in pairs(queue) do
    if " + ByMessage + @" then found = entry end
  end
end
if not found then error('message not in the game chat data') end
local vm = package.loaded['ui.view_model.chat_main_vm']
";

    // "rect": the game's own message list, which its cards are placed beside
    const string Anchor = @"
local function find(parent, name)
  for i = 0, parent.childCount - 1 do
    local child = parent:GetChild(i)
    if child.name == name then return child end
    local deeper = find(child, name)
    if deeper then return deeper end
  end
end
local root = UnityEngine.GameObject.Find('zuiroot').transform
local list = find(root, 'main_chat_pc(Clone)')
local anchor = list and find(list, 'node_dialogue') or root
local rect = anchor:GetComponent('RectTransform')
";

    const string Script = FindMessage + @"
local captured
local original = vm.addLinkClick
vm.addLinkClick = function(_, _, links, message) captured = { links = links, message = message } end
local ok, err = pcall(vm.GetShowMsg, found)
vm.addLinkClick = original
if not ok then error(tostring(err)) end
if not captured or not captured.links then error('the message has no links') end
local link
for _, candidate in pairs(captured.links) do
  local value = candidate.value
  if value and value.configId == @ITEM@ then link = candidate break end
end
if not link then error('the link is not in the message') end
" + Anchor + @"
vm.onClickItemShare(link, rect, captured.message)
";

    const string SharedScript = FindMessage + @"
local captured
local original = vm.addLinkClick
vm.addLinkClick = function(_, _, links, message) captured = { links = links, message = message } end
local ok, err = pcall(vm.GetShowMsg, found)
vm.addLinkClick = original
if not ok then error(tostring(err)) end
if not captured or not captured.links then error('the message has no links') end
local link
local seen = 0
for i = 1, #captured.links do
  local candidate = captured.links[i]
  if candidate.type == @KIND@ and candidate.value then
    if seen == @ORDINAL@ then link = candidate break end
    seen = seen + 1
  end
end
if not link then error('the link is not in the message') end
vm.@CLICK@(link)
";

    const string OwnScript = FindMessage + @"
local click
local text = { AddListener = function(_, handler) click = handler end }
" + Anchor + @"
vm.GetShowMsg(found, text, rect)
if not click then error('the message has no links') end
click('1')
";
}
