namespace StarOverlay.CollectFinder;

/// <summary>
/// What the plugin asks the game. Measured in the game (몽테놀 계곡, scene 10):
/// <list type="bullet">
/// <item>The collectables of the current scene are in CollectionEntityTableMgr (UId, Id, Position); CollectionTableMgr.Type of the Id: 2 = a world treasure chest
/// ("월드 일반/고급/호화 보물 상자"), 0 = something to read (a book, a letter, a record), 1 = a gathering spot (not listed).</item>
/// <item>A thing to read gives an item (CollectionTable.AwardId[1] → AwardTableMgr.GroupContent[1][1], e.g. 1031398); once read it stands in
/// CharSerialize.handbookData.unlockNoteReadingBookMap[item] = {unlock = true} (per character).</item>
/// <item>The game sends the entities of the area only (everything within about 65 m was there); a chest that was opened is not sent at all any more (measured: opened with the
/// game's button, its entity went and nothing in CharSerialize changed but saveSerial).</item>
/// <item>The game offers a collectable's interaction button within 2 m (InteractiveTable 1001 chest / 1006 thing to read: TriggerRange 2; CollectionTable PickRange 2).
/// The interaction template is CollectionTable.InteractionTemplate[1][2] (1001, 1006). The button sends World.Interaction {type 1, objectId = uuid, templateId, seatGroupIndex -1};
/// the server took that request from 4.03 m and refused it from 10 m (ErrInteractionDistance 4952). The automatic opening sends it within 3.8 m (<see cref="AutoOpener"/>).</item>
/// </list>
/// The regular look is the game operation "collect.look" (the agent, C# only); "collect.states" and "collect.avail" (C# only) when a map came and when they may have changed;
/// "collect.open" and "collect.result" ask the game's Lua only when an item is opened. The Lua below runs only when the map changed (<see cref="Tables"/>) and after a thing to
/// read was picked up (<see cref="Books"/>); neither is a server request.
/// </summary>
internal static class CollectScripts
{
    /// <summary>The agent's game operation of the regular look.</summary>
    internal const string Look = "collect.look";

    /// <summary>The agent's game operation of an opening: args "uid|template|send" (the request) or "uid|template|press" (the game's button).</summary>
    internal const string Open = "collect.open";

    /// <summary>The agent's game operation that lists the object states the server told (C# values only).</summary>
    internal const string States = "collect.states";

    /// <summary>The agent's game operation that tells which collectables the game would make now (C#, read only): args "uid,uid,…"; see <see cref="CollectMap.ParseAvail"/>.</summary>
    internal const string Avail = "collect.avail";

    /// <summary>The agent's game operation that reads the server's answer to a request sent: args "uid".</summary>
    internal const string Result = "collect.result";

    /// <summary>
    /// Once per map: the scene, the character and the collectables of the scene with what is already read: "wait" while there is no player, else head|scene|charId and a line per
    /// collectable of CollectionTable.Type 0 or 2 i|uid|kind|configId|x|y|z|read|template|itemType|name (itemType: ItemTable.Type of the item it gives, -1 unknown; which of them
    /// are listed is decided by <see cref="CollectKind.Of"/>). The game keeps what it read (uid and the item of a thing to read) for <see cref="Books"/>.
    /// </summary>
    internal const string Tables = @"
local Z = _G.Z
local okS, scene = pcall(function() return Z.StageMgr.GetCurrentSceneId() end)
if not okS or not scene then return 'wait' end
local items = {}
local ct = Z.TableMgr.GetTable('CollectionTableMgr')
local at = Z.TableMgr.GetTable('AwardTableMgr')
local itt = Z.TableMgr.GetTable('ItemTableMgr')
for _, v in pairs(Z.TableMgr.GetTable('CollectionEntityTableMgr').GetDatas()) do
  local row = ct.GetRow(v.Id, true)
  if row and (row.Type == 0 or row.Type == 2) then
    local book, tmpl, itype, gift = 0, 0, -1, 0
    pcall(function() tmpl = row.InteractionTemplate[1][2] end)
    pcall(function() gift = at.GetRow(row.AwardId[1], true).GroupContent[1][1] end)
    pcall(function() local r = itt.GetRow(gift, true); if r then itype = r.Type end end)
    if row.Type == 0 then book = gift end
    local p = v.Position
    items[#items + 1] = { uid = v.UId, kind = row.Type, id = v.Id, x = p[1], y = p[2], z = p[3], book = book or 0, tmpl = tmpl or 0, itype = itype or -1, name = (tostring(row.CollectionName):gsub('[|\r\n]', ' ')) }
  end
end
rawset(_G, '__starOverlayCollect', { scene = scene, items = items })
local read = {}
pcall(function() read = Z.ContainerMgr.CharSerialize.handbookData.unlockNoteReadingBookMap end)
local charId = 0
pcall(function() charId = Z.ContainerMgr.CharSerialize.charId end)
local out = { 'head|' .. tostring(scene) .. '|' .. tostring(charId) }
for _, it in ipairs(items) do
  local r = it.book ~= 0 and read[it.book]
  local done = r and r.unlock == true
  out[#out + 1] = string.format('i|%d|%d|%d|%.2f|%.2f|%.2f|%d|%d|%d|%s', it.uid, it.kind, it.id, it.x, it.y, it.z, done and 1 or 0, it.tmpl, it.itype, it.name)
end
return table.concat(out, '\n')
";

    /// <summary>After a thing to read was picked up: read|uid,uid,... (the things to read of the map read last by <see cref="Tables"/> that the handbook has); "none" before that.</summary>
    internal const string Books = @"
local box = rawget(_G, '__starOverlayCollect')
if not box or not box.items then return 'none' end
local read = {}
pcall(function() read = _G.Z.ContainerMgr.CharSerialize.handbookData.unlockNoteReadingBookMap end)
local out = {}
for _, it in ipairs(box.items) do
  local r = it.book ~= 0 and read[it.book]
  if r and r.unlock == true then out[#out + 1] = tostring(it.uid) end
end
return 'read|' .. table.concat(out, ',')
";
}
