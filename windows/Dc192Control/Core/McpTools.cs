using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace Dc192Control.Core;

/// <summary>What the AI tools need from the app. All members are called on the UI thread.</summary>
public interface IMcpHost
{
    Dc192Image Image { get; }
    IReadOnlyList<Device> Devices { get; }
    string BridgeText { get; }
    bool LiveAllowed { get; }
    /// <summary>Takes over the edited copies (null = unchanged); the previous state stays available for undo.</summary>
    void Commit(string what, Dc192Image? image, List<Device>? devices);
    /// <summary>Returns the name of the change that was undone; throws McpToolException if that is not possible.</summary>
    string Undo(bool force);
    Task<string> LoadFromBridgeAsync();
    /// <summary>Opens the app's own send dialog; nothing is sent before the user confirms there.</summary>
    void AskToSend();
    Task PlayNoteAsync(int note);
}

/// <summary>A tool failed for a reason the AI can fix or explain.</summary>
public sealed class McpToolException : Exception { public McpToolException(string m) : base(m) { } }

/// <summary>The tools an AI can call: pure logic on image and device list, no UI and no transport. Same tools as on the iPad.</summary>
public static class McpTools
{
    /// <summary>Names, descriptions and schemas of both apps: shared/mcp-tools.json, {"instructions": …, "tools": […]}.</summary>
    private static readonly JsonObject Definitions = Load();

    private static JsonObject Load()
    {
        using var s = typeof(McpTools).Assembly.GetManifestResourceStream("mcp-tools.json")!;
        return JsonNode.Parse(s)!.AsObject();
    }

    public static string Instructions => Definitions["instructions"]!.GetValue<string>();
    public static JsonNode List() => Definitions["tools"]!.DeepClone();

    /// <summary>Runs a tool; null if there is no tool with that name.</summary>
    public static async Task<JsonNode?> CallAsync(string name, JsonObject a, IMcpHost h)
    {
        switch (name)
        {
            case "get_overview": return Overview(h);
            case "get_scenes": return new JsonObject { ["scenes"] = new JsonArray(Items(a, "scenes").Select(s => (JsonNode)ReadScene(h, SceneOf(s))).ToArray()) };
            case "set_scenes": return SetScenes(a, h);
            case "set_chase": return SetChase(a, h);
            case "save_device": return SaveDevice(a, h);
            case "delete_device":
                var d = FindDevice(h.Devices, Str(a, "name") ?? throw Bad("name is missing"));
                h.Commit($"Gerät „{d.Name}“ gelöscht", null, h.Devices.Where(x => x != d).Select(x => x.Copy()).ToList());
                return Ok($"Deleted device '{d.Name}'.");
            case "set_console_settings": return SetSettings(a, h);
            case "undo": return Ok("Undone: " + h.Undo(Flag(a, "force")));
            case "load_from_bridge": return Ok(await h.LoadFromBridgeAsync());
            case "send_to_console":
                h.AskToSend();
                return Ok("The app now shows the send dialog. Nothing has been sent yet: the user has to prepare the console and confirm in the app.");
            case "play_live": return await PlayAsync(a, h);
            default: return null;
        }
    }

    // ----- arguments -----
    private static McpToolException Bad(string m) => new(m);
    private static JsonObject Ok(string m) => new() { ["message"] = m };
    private static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue(out string? s) ? s : null;
    private static string? Str(JsonObject o, string k) => Text(o[k]);
    private static bool Flag(JsonObject o, string k) => o[k] is JsonValue v && v.TryGetValue(out bool b) && b;

    private static double? Num(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue(out double d)) return d;
        if (v.TryGetValue(out int i)) return i;
        return v.TryGetValue(out string? s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d) ? d : null;
    }

    private static int? Int(JsonNode? n) => Num(n) is double d && d == Math.Floor(d) && Math.Abs(d) < 1e6 ? (int)d : null;

    private static int IntIn(JsonObject o, string k, int min, int max)
        => Int(o[k]) is int i && i >= min && i <= max ? i : throw Bad($"{k} must be a whole number from {min} to {max}");

    private static List<JsonObject> Items(JsonObject o, string k, bool required = true)
    {
        if (o[k] is null) return required ? throw Bad($"{k} is missing") : new();
        if (o[k] is not JsonArray arr) throw Bad($"{k} must be a list");
        return arr.Select(n => n as JsonObject ?? throw Bad($"{k} must contain objects")).ToList();
    }

    private static int SceneOf(JsonObject o) => Dc192Image.SceneIndex(IntIn(o, "bank", 1, Dc192Image.Banks) - 1, IntIn(o, "scene", 1, Dc192Image.ScenesPerBank) - 1);
    private static string SceneText(int i) => $"bank {i / Dc192Image.ScenesPerBank + 1} scene {i % Dc192Image.ScenesPerBank + 1}";
    private static JsonNode SceneJson(int i) => new JsonObject { ["bank"] = i / Dc192Image.ScenesPerBank + 1, ["scene"] = i % Dc192Image.ScenesPerBank + 1 };
    private static string Hex((byte r, byte g, byte b) c) => $"#{c.r:X2}{c.g:X2}{c.b:X2}";

    private static (byte r, byte g, byte b) Color(string? s)
    {
        var t = s?.Trim().TrimStart('#') ?? "";
        if (t.Length != 6 || !int.TryParse(t, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int v)) throw Bad($"'{s}' is not a colour, use #RRGGBB");
        return ((byte)(v >> 16), (byte)(v >> 8), (byte)v);
    }

    private static bool Same(string? a, string? b) => string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);

    private static Device FindDevice(IReadOnlyList<Device> list, string name)
        => list.FirstOrDefault(d => Same(d.Name, name)) ?? throw Bad($"There is no device '{name}'. Devices: {string.Join(", ", list.Select(d => d.Name))}");

    private static List<Device> FindDevices(IReadOnlyList<Device> list, string name)
    {
        if (list.Count == 0) throw Bad("No devices are set up yet. Create them with save_device or use raw channels");
        if (Same(name, "all")) return list.ToList();
        var exact = list.Where(d => Same(d.Name, name)).ToList();
        if (exact.Count > 0) return exact;
        var group = list.Where(d => d.Group != null && Same(d.Group, name)).ToList();
        return group.Count > 0 ? group : new() { FindDevice(list, name) };
    }

    // ----- reading -----
    private static JsonObject Overview(IMcpHost h)
    {
        var img = h.Image;
        var devices = new JsonArray();
        foreach (var d in h.Devices.OrderBy(d => d.Address))
        {
            var roles = d.Roles;
            var o = new JsonObject { ["name"] = d.Name, ["address"] = d.Address, ["channels"] = d.Channels, ["layout"] = FixtureProfile.Code(roles).PadRight(d.Channels, '-') };
            if (d.Group != null) o["group"] = d.Group;
            o["color_segments"] = FixtureProfile.Segments(roles).Length;
            o["has_dimmer"] = roles.Contains(ChannelRole.Dimmer);
            var values = new JsonArray();
            for (int c = 0; c < d.Channels; c++)
            {
                if (FixtureProfile.IsColorRole(roles[c])) continue;
                var v = new JsonObject { ["channel"] = c + 1, ["name"] = d.Label(c, roles[c]) };
                if (roles[c] == ChannelRole.Switch) v["type"] = "switch";
                if (roles[c] == ChannelRole.Select)
                {
                    v["type"] = "selection";
                    v["options"] = new JsonArray((d.Extra(c)?.Options ?? new()).Select(x => (JsonNode)x.Name).ToArray());
                }
                values.Add(v);
            }
            if (values.Count > 0) o["values"] = values;
            devices.Add(o);
        }
        var recorded = new JsonObject();
        for (int b = 0; b < Dc192Image.Banks; b++)
        {
            var l = Enumerable.Range(0, Dc192Image.ScenesPerBank).Where(s => img.IsRecorded(Dc192Image.SceneIndex(b, s))).Select(s => (JsonNode)(s + 1)).ToArray();
            if (l.Length > 0) recorded[$"{b + 1}"] = new JsonArray(l);
        }
        var chases = new JsonObject();
        for (int c = 0; c < Dc192Image.Chases; c++)
        {
            var steps = img.ChaseSteps(c);
            if (steps.Count > 0) chases[$"{c + 1}"] = new JsonArray(steps.Select(SceneJson).ToArray());
        }
        var joystick = new JsonArray();
        for (int f = 0; f < Dc192Image.Fixtures; f++)
            foreach (var axis in new[] { JoystickAxis.Pan, JoystickAxis.Tilt })
            {
                var j = img.GetJoystick(f, axis);
                if (j.Coarse != 0 || j.Fine != 0)
                    joystick.Add(new JsonObject { ["fixture"] = f + 1, ["axis"] = axis == JoystickAxis.Pan ? "pan" : "tilt", ["channel"] = j.Coarse, ["fine_channel"] = j.Fine, ["reverse"] = j.Reverse });
            }
        return new JsonObject
        {
            ["devices"] = devices,
            ["recorded_scenes_by_bank"] = recorded,
            ["chases"] = chases,
            ["console_settings"] = new JsonObject { ["midi_channel"] = img.MidiChannel, ["fade"] = img.FadeAll ? "all" : "pan_tilt", ["joystick"] = joystick },
            ["bridge"] = h.BridgeText,
            ["live_allowed"] = h.LiveAllowed
        };
    }

    private static JsonObject ReadScene(IMcpHost h, int idx)
    {
        var o = (JsonObject)SceneJson(idx);
        o["recorded"] = h.Image.IsRecorded(idx);
        if (!h.Image.IsRecorded(idx)) return o;
        var v = h.Image.GetScene(idx);
        var devices = new JsonArray();
        var used = new HashSet<int>();
        foreach (var d in h.Devices.OrderBy(d => d.Address))
        {
            var roles = d.Roles;
            var e = new JsonObject { ["device"] = d.Name };
            var segs = FixtureProfile.Segments(roles);
            if (segs.Length == 1) e["color"] = Hex(FixtureProfile.GetColor(v, d.Base, roles, segs[0]));
            else if (segs.Length > 1) e["segment_colors"] = new JsonArray(segs.Select(s => (JsonNode)Hex(FixtureProfile.GetColor(v, d.Base, roles, s))).ToArray());
            var inSegment = segs.SelectMany(s => s).ToHashSet();
            var values = new JsonObject();
            for (int c = 0; c < d.Channels && d.Base + c < v.Length; c++)
            {
                used.Add(d.Base + c);
                if (inSegment.Contains(c) && roles[c] != ChannelRole.UV) continue;
                var key = d.Label(c, roles[c]);
                if (values.ContainsKey(key)) key = $"{c + 1}";
                var x = d.Extra(c);
                int val = v[d.Base + c];
                var option = roles[c] == ChannelRole.Select ? x?.Options?.FirstOrDefault(p => p.Value == val)?.Name : null;
                if (roles[c] == ChannelRole.Switch && val == (x?.OnValue ?? 255)) option = "on";
                else if (roles[c] == ChannelRole.Switch && val == (x?.OffValue ?? 0)) option = "off";
                values[key] = option != null ? option : val;
            }
            if (values.Count > 0) e["values"] = values;
            devices.Add(e);
        }
        o["devices"] = devices;
        var raw = new JsonObject();
        for (int c = 0; c < v.Length; c++) if (v[c] != 0 && !used.Contains(c)) raw[$"{c + 1}"] = (int)v[c];
        if (raw.Count > 0) o["channels_without_device"] = raw;
        return o;
    }

    // ----- writing -----
    private static JsonObject SetScenes(JsonObject a, IMcpHost h)
    {
        var img = h.Image.Clone();
        var done = new List<int>();
        foreach (var s in Items(a, "scenes"))
        {
            int idx = SceneOf(s);
            byte[] v;
            try
            {
                if (s["copy_from"] is JsonObject from)
                {
                    int src = SceneOf(from);
                    if (!img.IsRecorded(src)) throw Bad($"copy_from: {SceneText(src)} is empty");
                    v = img.GetScene(src);
                }
                else v = Str(s, "start") switch { null or "keep" => img.GetScene(idx), "black" => new byte[Dc192Image.Channels], _ => throw Bad("start must be keep or black") };
                foreach (var d in Items(s, "devices", false)) ApplyDevice(v, d, h.Devices);
                if (s["channels"] is JsonObject raw)
                    foreach (var (k, val) in raw)
                    {
                        if (!int.TryParse(k, out int ch) || ch < 1 || ch > Dc192Image.Channels) throw Bad($"channels: '{k}' is not a DMX channel from 1 to 192");
                        v[ch - 1] = Byte(val, $"DMX {k}");
                    }
            }
            catch (McpToolException e) { throw Bad($"{SceneText(idx)}: {e.Message}. Nothing was changed."); }
            img.SetScene(idx, v);
            if (!done.Contains(idx)) done.Add(idx);
        }
        if (done.Count == 0) throw Bad("scenes is empty");
        var replaced = done.Where(h.Image.IsRecorded).ToList();
        h.Commit(done.Count == 1 ? $"{Dc192Image.SceneName(done[0])} geändert" : $"{done.Count} Szenen geändert", img, null);
        return new JsonObject
        {
            ["message"] = $"{done.Count} scene(s) saved in the app, not yet at the console.",
            ["changed_existing"] = new JsonArray(replaced.Select(SceneJson).ToArray()),
            ["new"] = new JsonArray(done.Except(replaced).Select(SceneJson).ToArray())
        };
    }

    private static byte Byte(JsonNode? n, string what)
        => Int(n) is int i && i >= 0 && i <= 255 ? (byte)i : throw Bad($"{what}: value must be 0 to 255");

    private static void ApplyDevice(byte[] v, JsonObject o, IReadOnlyList<Device> list)
    {
        var name = Str(o, "device") ?? throw Bad("device is missing");
        var targets = FindDevices(list, name);
        bool many = targets.Count > 1;   // a group may contain devices that lack a colour or a named value
        (byte r, byte g, byte b)? color = o["color"] is null ? null : Color(Str(o, "color"));
        var segColors = (o["segment_colors"] as JsonArray)?.Select(c => Color(Text(c))).ToList();
        double? bright = null;
        if (o["brightness"] is not null) bright = Num(o["brightness"]) is double p && p >= 0 && p <= 100 ? p / 100 : throw Bad("brightness must be 0 to 100");
        var unknown = (o["values"] as JsonObject)?.Select(x => x.Key).ToHashSet() ?? new();
        bool applied = false;
        foreach (var d in targets)
        {
            var roles = d.Roles;
            var segs = FixtureProfile.Segments(roles);
            bool dimmer = roles.Contains(ChannelRole.Dimmer);
            if (Flag(o, "off")) { d.SetAll(v, false); applied = true; }
            void Paint(int[][] which, (byte r, byte g, byte b) c)
            {
                double f = dimmer ? 1 : bright ?? 1;
                FixtureProfile.ApplyColor(v, d.Base, roles, which, (byte)Math.Round(c.r * f), (byte)Math.Round(c.g * f), (byte)Math.Round(c.b * f));
                applied = true;
            }
            if (segs.Length == 0 && !many && (color != null || segColors != null)) throw Bad($"'{d.Name}' has no colour channels");
            if (color is { } col && segs.Length > 0) Paint(segs, col);
            if (segColors != null && segs.Length > 0)
            {
                if (segColors.Count > segs.Length && !many) throw Bad($"'{d.Name}' has {segs.Length} colour segment(s), {segColors.Count} colours given");
                for (int i = 0; i < Math.Min(segColors.Count, segs.Length); i++) Paint(new[] { segs[i] }, segColors[i]);
            }
            if (bright != null && dimmer)
            {
                for (int c = 0; c < roles.Length; c++) if (roles[c] == ChannelRole.Dimmer) v[d.Base + c] = (byte)Math.Round(bright.Value * 255);
                applied = true;
            }
            else if (bright != null && color == null && segColors == null && !many)
                throw Bad($"'{d.Name}' has no dimmer channel; give a color together with brightness");
            if (o["values"] is JsonObject vals)
                foreach (var (key, val) in vals)
                {
                    int c = Enumerable.Range(0, d.Channels).Where(i => Same(d.Label(i, roles[i]), key)).DefaultIfEmpty(-1).First();
                    if (c < 0 && int.TryParse(key, out int num) && num >= 1 && num <= d.Channels) c = num - 1;
                    if (c < 0) continue;
                    unknown.Remove(key);
                    v[d.Base + c] = ChannelValue(d, c, roles[c], val);
                    applied = true;
                }
        }
        if (unknown.Count > 0)
            throw Bad($"'{name}' has no value '{unknown.First()}'. Available: {string.Join(", ", targets.SelectMany(d => Enumerable.Range(0, d.Channels).Select(i => d.Label(i, d.Roles[i]))).Distinct())}");
        if (!applied) throw Bad($"nothing to apply for '{name}': give color, segment_colors, brightness, off or values that this device has");
    }

    private static byte ChannelValue(Device d, int c, ChannelRole role, JsonNode? val)
    {
        var x = d.Extra(c);
        if (Text(val) is { } s && Int(val) == null)
        {
            if (role == ChannelRole.Switch && Same(s, "on")) return (byte)(x?.OnValue ?? 255);
            if (role == ChannelRole.Switch && Same(s, "off")) return (byte)(x?.OffValue ?? 0);
            if (role == ChannelRole.Select && x?.Options?.FirstOrDefault(p => Same(p.Name, s)) is { } opt) return (byte)opt.Value;
            throw Bad($"'{s}' is not possible for '{d.Label(c, role)}'" + (role == ChannelRole.Select ? $". Options: {string.Join(", ", (x?.Options ?? new()).Select(p => p.Name))}" : ""));
        }
        return Byte(val, d.Label(c, role));
    }

    private static JsonObject SetChase(JsonObject a, IMcpHost h)
    {
        int c = IntIn(a, "chase", 1, Dc192Image.Chases) - 1;
        var steps = Items(a, "steps").Select(SceneOf).ToList();
        if (steps.Count > Dc192Image.MaxChaseSteps) throw Bad($"A chase has at most {Dc192Image.MaxChaseSteps} steps");
        var img = h.Image.Clone();
        img.SetChaseSteps(c, steps);
        h.Commit($"Chase {c + 1} geändert", img, null);
        var r = Ok($"Chase {c + 1} now has {steps.Count} step(s) in the app, not yet at the console.");
        var empty = steps.Distinct().Where(s => !img.IsRecorded(s)).Select(SceneJson).ToArray();
        if (empty.Length > 0) r["warning_empty_scenes"] = new JsonArray(empty);
        return r;
    }

    private static JsonObject SaveDevice(JsonObject a, IMcpHost h)
    {
        var name = Str(a, "name")?.Trim();
        if (string.IsNullOrEmpty(name)) throw Bad("name is missing");
        var list = h.Devices.Select(x => x.Copy()).ToList();
        var d = list.FirstOrDefault(x => Same(x.Name, name));
        bool isNew = d == null;
        if (d == null)
        {
            if (Str(a, "layout") == null) throw Bad("A new device needs a layout, for example RGBW");
            list.Add(d = new Device { Name = name });
        }
        if (Str(a, "new_name") is { } nn && nn.Trim().Length > 0) d.Name = nn.Trim();
        if (list.Any(x => x != d && Same(x.Name, d.Name))) throw Bad($"There is already a device '{d.Name}'");
        if (Str(a, "layout") is { } layout)
        {
            var code = FixtureProfile.Normalize(layout);
            if (code.Length == 0 || code.Length != layout.Trim().Length) throw Bad("layout may contain only R G B W A U D S X L and -, at most 32 channels");
            d.Code = code; d.Channels = code.Length; d.Extras = new();
        }
        if (a["address"] is not null) d.Address = IntIn(a, "address", 1, Dc192Image.Channels);
        else if (isNew) d.Address = Device.FreeAddress(list.Where(x => x != d), d.Channels);
        if (d.LastAddress > Dc192Image.Channels) throw Bad($"The device would end at DMX {d.LastAddress}, the last channel is 192");
        if (Str(a, "group") is { } g) d.Group = g.Trim().Length == 0 ? null : g.Trim();
        foreach (var i in Items(a, "channel_info", false))
        {
            var x = d.ExtraFor(IntIn(i, "channel", 1, d.Channels) - 1);
            if (Str(i, "name") is { } cn) x.Name = cn.Trim();
            if (i["on"] is not null) x.On = IntIn(i, "on", 0, 255);
            if (i["off"] is not null) x.Off = IntIn(i, "off", 0, 255);
            if (i["options"] is not null) x.Options = Items(i, "options").Select(p => new ChannelOption { Name = Str(p, "name") ?? "", Value = IntIn(p, "value", 0, 255) }).ToList();
        }
        d.Clamp();
        h.Commit(isNew ? $"Gerät „{d.Name}“ angelegt" : $"Gerät „{d.Name}“ geändert", null, list);
        var r = Ok($"{(isNew ? "Created" : "Changed")} '{d.Name}': DMX {d.Address} to {d.LastAddress}, layout {d.Code}.");
        var over = list.Where(d.Overlaps).Select(x => (JsonNode)x.Name).ToArray();
        if (over.Length > 0) r["warning_overlaps_with"] = new JsonArray(over);
        return r;
    }

    private static JsonObject SetSettings(JsonObject a, IMcpHost h)
    {
        var img = h.Image.Clone();
        var joystick = Items(a, "joystick", false);
        if (a["midi_channel"] is null && a["fade"] is null && joystick.Count == 0) throw Bad("Nothing to change: give midi_channel, fade or joystick");
        if (a["midi_channel"] is not null) img.MidiChannel = IntIn(a, "midi_channel", 1, 16);
        if (a["fade"] is not null) img.FadeAll = Str(a, "fade") switch { "all" => true, "pan_tilt" => false, _ => throw Bad("fade must be all or pan_tilt") };
        foreach (var j in joystick)
        {
            var axis = Str(j, "axis") switch { "pan" => JoystickAxis.Pan, "tilt" => JoystickAxis.Tilt, _ => throw Bad("axis must be pan or tilt") };
            img.SetJoystick(IntIn(j, "fixture", 1, Dc192Image.Fixtures) - 1, axis,
                new JoystickAssignment(IntIn(j, "channel", 0, 16), j["fine_channel"] is null ? 0 : IntIn(j, "fine_channel", 0, 16), Flag(j, "reverse")));
        }
        h.Commit("Pult-Einstellungen geändert", img, null);
        return Ok("Saved in the app. It takes effect at the console after sending.");
    }

    private static async Task<JsonObject> PlayAsync(JsonObject a, IMcpHost h)
    {
        if (!h.LiveAllowed) throw Bad("Live control by the AI is switched off. The user can allow it in the app on the page 'KI-Zugriff'");
        if (new[] { "bank", "scene", "chase", "command" }.Count(k => a[k] is not null) != 1) throw Bad("Give exactly one of bank, scene, chase, command");
        int note = a["bank"] is not null ? Dc192Midi.Bank(IntIn(a, "bank", 1, 30) - 1)
            : a["scene"] is not null ? Dc192Midi.Scene(IntIn(a, "scene", 1, 8) - 1)
            : a["chase"] is not null ? Dc192Midi.Chase(IntIn(a, "chase", 1, 12) - 1)
            : Str(a, "command") switch { "audio" => Dc192Midi.Audio, "auto" => Dc192Midi.Auto, "blackout" => Dc192Midi.Blackout, _ => throw Bad("command must be audio, auto or blackout") };
        await h.PlayNoteAsync(note);
        return Ok($"Sent to the console: {Dc192Midi.Describe(note)}. The console gives no feedback.");
    }
}
