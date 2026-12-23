using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace StarOverlay.Ingame.Protocol;

public static class Protocol
{
    /// <summary>Raised when the message set changes in a way an older side cannot read.</summary>
    public const int Version = 5; // 2: the plugin states are one "state" message, game operations are "call" / "call-result"; 3: chat lines come as "chat" messages (full, then only changes); 4: list rows may come as "rows" messages, rows leave out default values; 5: a window of a snapshot that did not change is sent by its id only

    /// <summary>Largest line either side accepts. A meter snapshot is small; a long 20-person raid record is a few MB.</summary>
    public const int MaxLineBytes = 8 * 1024 * 1024;

    /// <summary>
    /// The pipe between the in-game agent and the service of one game: per Windows user and per game folder, so two clients started together each get their own
    /// service (one pipe takes one connection). Both sides write the folder the same way here, so they always agree on the name.
    /// </summary>
    public static string PipeName(string userSid, string gameFolder) => "StarOverlay.Ingame." + userSid + "." + FolderKey(gameFolder);

    static string FolderKey(string folder)
    {
        var text = (folder ?? "").Replace('/', '\\').TrimEnd('\\').ToLowerInvariant();
        using var sha = System.Security.Cryptography.SHA256.Create();
        var hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(text));
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < 6; i++) sb.Append(hash[i].ToString("x2"));
        return sb.ToString();
    }
}

public static class ProtocolJson
{
    static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        // keep Korean and Japanese readable in logs and smaller on the wire
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    /// <summary>One line, no line breaks inside (string contents are escaped).</summary>
    public static string Write(Envelope message) => JsonSerializer.Serialize(message, Options);

    public static string WriteWindows(IReadOnlyList<WindowDto> windows) => JsonSerializer.Serialize(windows, Options);

    /// <summary>One window as text: two windows with the same text look the same.</summary>
    public static string WriteWindow(WindowDto window) => JsonSerializer.Serialize(window, Options);

    /// <summary>A window that is as it was in the snapshot sent before (<see cref="WindowDto.Same"/>).</summary>
    public static string WriteSame(string id) => "{\"id\":" + JsonSerializer.Serialize(id, Options) + ",\"same\":true}";

    /// <summary>
    /// The windows of a snapshot in its order, those sent by their id only taken from the snapshot before (the same objects). One that is not known is left out: a new agent
    /// gets every window whole right after it connected.
    /// </summary>
    public static List<WindowDto> Resolve(List<WindowDto> windows, List<WindowDto>? before)
    {
        var whole = new List<WindowDto>(windows.Count);
        foreach (var window in windows)
        {
            var known = window.Same == true ? before?.Find(w => w.Id == window.Id) : window;
            if (known is not null) whole.Add(known);
        }

        return whole;
    }

    /// <summary>One row as text: two rows with the same text look the same.</summary>
    public static string WriteRow(RowDto row) => JsonSerializer.Serialize(row, Options);

    /// <summary>The state message of one plugin part (<see cref="StateKey"/>).</summary>
    public static Envelope State<T>(string key, T value) =>
        new() { T = MessageType.State, State = new StateDto { Key = key, Json = JsonSerializer.Serialize(value, Options) } };

    /// <summary>The state inside a state message; null when it is missing or cannot be read.</summary>
    public static T? ReadState<T>(StateDto? state) where T : class
    {
        if (state is null || string.IsNullOrEmpty(state.Json)) return null;
        try
        {
            return JsonSerializer.Deserialize<T>(state.Json, Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static Envelope? Read(string line)
    {
        if (string.IsNullOrWhiteSpace(line) || line.Length > Protocol.MaxLineBytes) return null;
        try
        {
            return JsonSerializer.Deserialize<Envelope>(line, Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>Layout rules shared by the service (defaults, limits) and the agent (pixels), testable without Unity.</summary>
public static class LayoutMath
{
    public const double ReferenceWidth = 1920;
    public const double ReferenceHeight = 1080;
    public const double MinWidth = 0.08;
    public const double MinHeight = 0.04;

    public static LayoutDto Clamp(LayoutDto layout)
    {
        var w = Math.Clamp(layout.W <= 0 ? MinWidth : layout.W, MinWidth, 1.0);
        var h = Math.Clamp(layout.H <= 0 ? MinHeight : layout.H, MinHeight, 1.0);
        return new LayoutDto
        {
            W = w,
            H = h,
            X = Math.Clamp(layout.X, 0, 1 - w),
            Y = Math.Clamp(layout.Y, 0, 1 - h),
            Opacity = Math.Clamp(layout.Opacity, 20, 100),
            Collapsed = layout.Collapsed,
            HeaderHidden = layout.HeaderHidden,
            WindowHidden = layout.WindowHidden,
            Channels = layout.Channels,
        };
    }

    /// <summary>Where the n-th window goes when nothing is stored yet: a cascade down the left side.</summary>
    public static LayoutDto Default(int index, double width, double height)
    {
        var column = index / 4;
        var row = index % 4;
        return Clamp(new LayoutDto { X = 0.02 + column * 0.27, Y = 0.08 + row * 0.2, W = width, H = height });
    }

    /// <summary>Pixel rectangle (x, y, width, height) on a canvas that has the reference size.</summary>
    public static (double X, double Y, double W, double H) ToReferencePixels(LayoutDto layout) =>
        (layout.X * ReferenceWidth, layout.Y * ReferenceHeight, layout.W * ReferenceWidth, layout.H * ReferenceHeight);

    /// <summary>
    /// Pointer movement from Unity (screen pixels, Y grows upwards) as a layout delta in reference pixels (Y grows downwards,
    /// like the layout). Unity reports the pointer with Y up, the window layout counts from the top.
    /// </summary>
    public static (double X, double Y) FromPointerDelta(double pointerX, double pointerY, double scale)
    {
        var s = scale <= 0 ? 1 : scale;
        return (pointerX / s, -pointerY / s);
    }

    /// <summary>Normalized position after dragging by a pixel delta on the reference canvas.</summary>
    public static LayoutDto Moved(LayoutDto layout, double deltaX, double deltaY) =>
        Clamp(new LayoutDto
        {
            X = layout.X + deltaX / ReferenceWidth,
            Y = layout.Y + deltaY / ReferenceHeight,
            W = layout.W,
            H = layout.H,
            Opacity = layout.Opacity,
            Collapsed = layout.Collapsed,
            HeaderHidden = layout.HeaderHidden,
            WindowHidden = layout.WindowHidden,
            Channels = layout.Channels,
        });

    public static LayoutDto Resized(LayoutDto layout, double deltaX, double deltaY) =>
        Clamp(new LayoutDto
        {
            X = layout.X,
            Y = layout.Y,
            W = layout.W + deltaX / ReferenceWidth,
            H = layout.H + deltaY / ReferenceHeight,
            Opacity = layout.Opacity,
            Collapsed = layout.Collapsed,
            HeaderHidden = layout.HeaderHidden,
            WindowHidden = layout.WindowHidden,
            Channels = layout.Channels,
        });
}
