using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using StarOverlay.Framework;
using Google.Protobuf;
using Zproto;

namespace StarOverlay.Game;

/// <summary>
/// A row of the game's ChatHyperlink table: the sentence of a notice or a shared thing. <paramref name="Type"/> is how the game's chat draws it (0 = inside a
/// player's own message); with <paramref name="InSystem"/> the game puts it in its system channel instead of the one it came on.
/// <paramref name="Channels"/>: where the game puts it when it makes the notice itself.
/// </summary>
internal sealed record ChatPhrase(int Type, string Content, bool InSystem, IReadOnlyList<int> Channels);

/// <summary>
/// The notices and shares of the game's chat (guild news, loot of others, a home, fishing ...): the message carries only the number of a sentence and the values
/// for its gaps. The sentences come from the game's own table (saved by the agent with the other tables); the gaps are filled by the rules of the game's
/// chat_main_vm (calcHyperLink and calcNoticeParam). Without the table, or for a number it does not have, nothing is known here.
/// </summary>
internal static partial class ChatPhrases
{
    static volatile IReadOnlyDictionary<int, ChatPhrase> _rows = new Dictionary<int, ChatPhrase>();
    static volatile IReadOnlyDictionary<int, string> _buildings = new Dictionary<int, string>();

    public static void Set(IReadOnlyDictionary<int, ChatPhrase> rows) => _rows = rows;

    public static void SetBuildings(IReadOnlyDictionary<int, string> names) => _buildings = names;

    public static ChatPhrase? Of(ChatMsgInfo info) => info.ChatHypertext is { ConfigId: not 0 } text && _rows.TryGetValue((int)text.ConfigId, out var row) ? row : null;

    /// <summary>The table as the agent saved it; empty when it is not there.</summary>
    public static Dictionary<int, ChatPhrase> Read(string path) => ReadRows(path, row =>
        row.TryGetProperty("Content", out var content) && content.ValueKind == JsonValueKind.String && content.GetString() is { Length: > 0 } text
            ? new ChatPhrase(row.TryGetProperty("Type", out var type) && type.TryGetInt32(out var kind) ? kind : 0, text, row.TryGetProperty("IsShowInsystem", out var system) && system.ValueKind == JsonValueKind.True,
                row.TryGetProperty("ChannelId", out var channels) && channels.ValueKind == JsonValueKind.Array ? channels.EnumerateArray().Select(c => c.TryGetInt32(out var channel) ? channel : 0).ToArray() : [])
            : null);

    /// <summary>The names of the guild's buildings ("이벤트 센터").</summary>
    public static Dictionary<int, string> ReadBuildings(string path) => ReadRows(path, row =>
        row.TryGetProperty("BuildingName", out var name) && name.ValueKind == JsonValueKind.String && name.GetString() is { Length: > 0 } text ? text : null);

    static Dictionary<int, T> ReadRows<T>(string path, Func<JsonElement, T?> read) where T : class
    {
        var map = new Dictionary<int, T>();
        if (!File.Exists(path)) return map;
        try
        {
            using var stream = File.OpenRead(path);
            using var document = JsonDocument.Parse(stream);
            foreach (var entry in document.RootElement.EnumerateObject())
                if (int.TryParse(entry.Name, out var id) && read(entry.Value) is { } row) map[id] = row;
        }
        catch (Exception)
        {
        }

        return map;
    }

    /// <summary>
    /// The sentence with its gaps filled. The game's marks (style, underline) are left out; what the game makes clickable ("바로가기", a shared thing) and the items
    /// become links. A gap without a value is left empty. A shared home has no link mark in its sentence: the game opens it by a button, here the sentence is the link.
    /// </summary>
    public static (string Text, IReadOnlyList<ChatLink> Links) Fill(ChatPhrase phrase, ChatMsgInfo info, string sender)
    {
        var values = Values(info, sender);
        return Fill(phrase, values.Text, values.Item, values.Home, 0);
    }

    /// <summary>
    /// A notice the game made itself (chat_main_vm.addTipsByConfigId): its number, then a line "gap=value" for each value, with the names the sentence uses. It joins
    /// the channels the game's table names for it, without the banner over the screen. The same words again within two seconds are one notice. False: nothing was added.
    /// </summary>
    public static bool AddClientNotice(string notice)
    {
        var lines = notice.Split('\n');
        if (!int.TryParse(lines[0], out var id)) return false;
        if (!_rows.TryGetValue(id, out var phrase))
        {
            GameCapture.TraceChat($"client notice without its sentence: config {id}");
            return false;
        }

        var values = new Dictionary<string, string>();
        foreach (var line in lines.Skip(1))
            if (line.IndexOf('=') is > 0 and var cut) values[line[..cut]] = AnyMark().Replace(line[(cut + 1)..], "");
        var (text, links) = Fill(phrase, gap => values.GetValueOrDefault(gap, ""), _ => null, false, id);
        var added = false;
        foreach (var type in phrase.Channels)
        {
            if (type is 0 or GameCapture.TopNoticeChannel) continue;
            var channel = LiveChat.ChannelName(type);
            var now = DateTime.Now;
            if (LiveChat.Lines.Any(line => line.Channel == channel && line.Notice && line.Text == text && (now - line.At).Duration() < TimeSpan.FromSeconds(2))) continue;
            added |= LiveChat.Add(0, channel, "", text, now, links: links, notice: true);
        }

        return added;
    }

    static (string Text, IReadOnlyList<ChatLink> Links) Fill(ChatPhrase phrase, Func<string, string> value, Func<string, int?> itemOf, bool home, int notice)
    {
        var links = new List<ChatLink>();
        var content = StyleMark().Replace(phrase.Content, "");
        if (home && !content.Contains("<link", StringComparison.Ordinal)) content = "<link=1>" + content + "</link>";
        var text = new StringBuilder();
        var at = 0;
        foreach (Match match in LinkMark().Matches(content))
        {
            Gaps(content[at..match.Index]);
            at = match.Index + match.Length;
            var words = Gap().Replace(match.Groups[1].Value, gap => value(gap.Groups[1].Value)).Trim();
            if (words.Length > 0) Link(new ChatLink(0, 1, words, Shared: true, Notice: notice));
        }

        Gaps(content[at..]);
        return (Framed().Replace(text.ToString(), "$1").Trim(), links); // "[ 링크 ]": the link has its own brackets here

        void Link(ChatLink link)
        {
            text.Append(ChatItems.Marker(links.Count));
            links.Add(link);
        }

        void Gaps(string part)
        {
            var from = 0;
            foreach (Match gap in Gap().Matches(part))
            {
                text.Append(part, from, gap.Index - from);
                from = gap.Index + gap.Length;
                var name = gap.Groups[1].Value;
                if (itemOf(name) is { } item) Link(new ChatLink(item, 1));
                else text.Append(value(name));
            }

            text.Append(part, from, part.Length - from);
        }
    }

    [GeneratedRegex(@"<(?!link=|/link>)[^<>]*>")]
    private static partial Regex StyleMark();

    [GeneratedRegex("<[^<>]*>")]
    private static partial Regex AnyMark();

    [GeneratedRegex(@"<link=[^<>]*>(.*?)</link>", RegexOptions.Singleline)]
    private static partial Regex LinkMark();

    [GeneratedRegex(@"\{\*\s*(.*?)\s*\*\}")]
    private static partial Regex Gap();

    [GeneratedRegex("\\[\\s*(\uE000\\d+\uE001)\\s*\\]")]
    private static partial Regex Framed();

    /// <summary>The values a message carries, by the names the sentences use for them.</summary>
    static Filling Values(ChatMsgInfo info, string sender)
    {
        var f = new Filling { Sender = sender, Message = info.MsgText ?? "" };
        foreach (var holder in info.ChatHypertext.HypertextContents)
        {
            var bytes = holder.BytesContent;
            try
            {
                switch (holder.Type)
                {
                    case PlaceHolderType.String:
                        f.Strings[f.Shares ? 1 : 0] = ChatItems.StringOf(bytes); // the words before the shared thing and after it
                        continue;
                    case PlaceHolderType.Val:
                        f.Numbers.Add(PlaceHolderVal.Parser.ParseFrom(bytes).Value);
                        break;
                    case PlaceHolderType.Player:
                        f.Players.Add(PlaceHolderPlayer.Parser.ParseFrom(bytes).Name);
                        break;
                    case PlaceHolderType.Item:
                        f.Items.Add((int)PlaceHolderItem.Parser.ParseFrom(bytes).ConfigId);
                        break;
                    case PlaceHolderType.Union:
                        f.Building = _buildings.GetValueOrDefault((int)PlaceHolderUnion.Parser.ParseFrom(bytes).Build, "");
                        break;
                    case PlaceHolderType.Buff:
                        f.Buffs.Add(BuffBook.Find(PlaceHolderBuff.Parser.ParseFrom(bytes).BuffId)?.Name ?? "");
                        break;
                    case PlaceHolderType.Timestamp:
                        f.Time = DateTimeOffset.FromUnixTimeSeconds(PlaceHolderTimestamp.Parser.ParseFrom(bytes).Timestamp).LocalDateTime.ToString("yyyy-MM-dd HH:mm");
                        break;
                    case PlaceHolderType.FishItem:
                        f.Fish = PlaceHolderFishItem.Parser.ParseFrom(bytes).FishId;
                        break;
                    case PlaceHolderType.FishRank:
                        var rank = PlaceHolderFishRank.Parser.ParseFrom(bytes);
                        (f.Fish, f.Rank) = (rank.FishId, rank.Rank.ToString());
                        break;
                    case HomelandShare:
                        f.Home = true;
                        break;
                    case BlueprintShare:
                        f.HomeOwner = StringField(bytes, 2);
                        break;
                }
            }
            catch (Exception e) when (e is InvalidProtocolBufferException or ArgumentOutOfRangeException)
            {
                // a broken value: its gap stays empty
            }

            f.Shares = true;
        }

        return f;
    }

    // two kinds the protocol files here do not have yet (the game's E.PlaceHolderType): a shared home, a garden blueprint (ChatBlueprintShareData, its field 2 is the owner's name)
    const PlaceHolderType HomelandShare = (PlaceHolderType)14;
    const PlaceHolderType BlueprintShare = (PlaceHolderType)15;

    static string StringField(ByteString bytes, int field)
    {
        var reader = bytes.CreateCodedInput();
        while (reader.ReadTag() is var tag and not 0)
        {
            if (tag == WireFormat.MakeTag(field, WireFormat.WireType.LengthDelimited)) return reader.ReadString();
            reader.SkipLastField();
        }

        return "";
    }

    sealed class Filling
    {
        public string Sender = "", Message = "", Building = "", Time = "", Rank = "", HomeOwner = "";
        public readonly string[] Strings = ["", ""];
        public readonly List<uint> Numbers = [];
        public readonly List<string> Players = [], Buffs = [];
        public readonly List<int> Items = [];
        public int Fish;
        public bool Home, Shares;

        /// <summary>"item.name", "item.names[2]": the item of that gap; null when it is another gap or has no item.</summary>
        public int? Item(string gap) => Split(gap) is ("item.name" or "item.names", var n) && n <= Items.Count && Items[n - 1] != 0 ? Items[n - 1] : null;

        public string Text(string gap)
        {
            var (name, n) = Split(gap);
            return name switch
            {
                "player.name" or "player.names" => At(Players, n) is { Length: > 0 } player ? player : gap == "player.names" ? Sender : "",
                "val" or "arrVal" => n <= Numbers.Count ? Numbers[n - 1].ToString() : "",
                "string" => gap != "string" ? At(Strings, n) : Message.Length > 0 ? Message : Strings[0],
                "union.build" => Building,
                "buff.name" or "buff.names" => At(Buffs, n),
                "timestamp" => Time,
                "home.playerName" => HomeOwner.Length > 0 ? HomeOwner : Sender,
                "fishing.playerName" => Sender,
                "fishing.fishName" => Fish != 0 ? ItemBook.NameOf(Fish) : "",
                "fishing.rank" => Rank,
                _ => "",
            };
        }

        static string At(IReadOnlyList<string> list, int n) => n <= list.Count ? list[n - 1] : "";

        // "player.names[2]" -> ("player.names", 2), "val3" -> ("val", 3), "val" -> ("val", 1)
        static (string Name, int Number) Split(string gap)
        {
            var match = Numbered().Match(gap);
            return match.Success && int.TryParse(match.Groups[2].Value, out var n) && n > 0 ? (match.Groups[1].Value, n) : (gap, 1);
        }
    }

    [GeneratedRegex(@"^(.*?)\[?(\d+)\]?$")]
    private static partial Regex Numbered();
}
