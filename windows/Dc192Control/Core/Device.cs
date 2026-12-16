using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Dc192Control.Core;

/// <summary>
/// A lamp or other DMX device: name, start address and channel layout. Stored only in the app –
/// the console just has 192 channels per scene. Same JSON shape as the iPad app (for export/import).
/// </summary>
public sealed class Device
{
    public const int MaxChannels = 32;

    [JsonPropertyName("id")] public Guid Id { get; set; } = Guid.NewGuid();
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    /// <summary>First DMX channel, 1…192.</summary>
    [JsonPropertyName("address")] public int Address { get; set; } = 1;
    [JsonPropertyName("channels")] public int Channels { get; set; } = 1;
    /// <summary>One letter per channel (see FixtureProfile).</summary>
    [JsonPropertyName("code")] public string Code { get; set; } = "";

    /// <summary>Names, switch values and selection entries for single channels (0-based channel index).</summary>
    [JsonPropertyName("extras")] public List<ChannelExtra> Extras { get; set; } = new();

    /// <summary>Devices with the same group (e.g. the heads of a multibar and its shared speed control) share one card in the scenes.</summary>
    [JsonPropertyName("group"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Group { get; set; }

    [JsonIgnore] public int Base => Address - 1;
    [JsonIgnore] public int LastAddress => Address + Channels - 1;
    [JsonIgnore] public ChannelRole[] Roles => FixtureProfile.Parse(Code, Channels);
    [JsonIgnore] public string TypeName => FixtureProfile.TypeName(this);
    [JsonIgnore] public string ChannelText => Channels == 1 ? $"DMX {Address}" : $"DMX {Address}–{LastAddress}";

    public bool Overlaps(Device o) => o.Id != Id && Address <= o.LastAddress && o.Address <= LastAddress;

    public ChannelExtra? Extra(int ch) => Extras.FirstOrDefault(e => e.Ch == ch);

    public ChannelExtra ExtraFor(int ch)
    {
        var e = Extra(ch);
        if (e == null) Extras.Add(e = new ChannelExtra { Ch = ch });
        return e;
    }

    /// <summary>Name shown for one channel: its own name, else the role.</summary>
    public string Label(int ch, ChannelRole role)
    {
        var n = Extra(ch)?.Name;
        if (!string.IsNullOrWhiteSpace(n)) return n.Trim();
        return role switch
        {
            ChannelRole.None => $"Kanal {ch + 1}", ChannelRole.Switch => "Schalter", ChannelRole.Select => "Auswahl",
            _ => FixtureProfile.RoleName(role)
        };
    }

    public bool HasName(int ch) => !string.IsNullOrWhiteSpace(Extra(ch)?.Name);

    /// <summary>Name inside its group card: "Multibar Teil 2" in group "Multibar" → "Teil 2".</summary>
    public string ShortName
    {
        get
        {
            var g = Group?.Trim();
            if (string.IsNullOrEmpty(g) || !Name.StartsWith(g + " ", StringComparison.OrdinalIgnoreCase)) return Name;
            var rest = Name[(g.Length + 1)..].Trim(' ', '-', '–');
            return rest.Length == 0 ? Name : rest;
        }
    }

    public void Clamp()
    {
        Code = FixtureProfile.Normalize(Code);
        Group = string.IsNullOrWhiteSpace(Group) ? null : Group.Trim();
        Channels = Math.Clamp(Channels, 1, MaxChannels);
        Address = Math.Clamp(Address, 1, Dc192Image.Channels - Channels + 1);
        Extras ??= new();
        Extras = Extras.Where(e => e != null && e.Ch >= 0 && e.Ch < Channels).GroupBy(e => e.Ch).Select(g => g.First()).OrderBy(e => e.Ch).ToList();
        foreach (var e in Extras) e.Clamp();
    }

    public Device Copy()
    {
        var d = (Device)MemberwiseClone();
        d.Extras = Extras.Select(e => e.Copy()).ToList();
        return d;
    }

    /// <summary>Replaces the layout with a preset.</summary>
    public void ApplyPreset(Block p)
    {
        Code = p.Code;
        if (p.Code.Length > 0) Channels = p.Code.Length;
        Extras = (p.Extras ?? Array.Empty<ChannelExtra>()).Select(e => e.Copy()).ToList();
        Clamp();
    }

    /// <summary>Appends a building block (e.g. RGB to a fog machine). Returns false if the device would get too many channels.</summary>
    public bool Append(Block b)
    {
        if (Channels + b.Code.Length > MaxChannels) return false;
        var roles = Roles;
        Code = FixtureProfile.Code(roles).PadRight(Channels, '-') + b.Code;
        foreach (var e in b.Extras ?? Array.Empty<ChannelExtra>()) { var c = e.Copy(); c.Ch += Channels; Extras.Add(c); }
        Channels += b.Code.Length;
        Clamp();
        return true;
    }

    public void RemoveChannel(int ch)
    {
        if (Channels <= 1 || ch < 0 || ch >= Channels) return;
        var roles = Roles.ToList();
        roles.RemoveAt(ch);
        Code = FixtureProfile.Code(roles.ToArray());
        Extras.RemoveAll(e => e.Ch == ch);
        foreach (var e in Extras) if (e.Ch > ch) e.Ch--;
        Channels--;
        Clamp();
    }

    /// <summary>"Full" switches the light on (colour, dimmer, plain channels); "off" sets everything to 0 and switches to their off value.</summary>
    public void SetAll(byte[] scene, bool on)
    {
        var roles = Roles;
        for (int i = 0; i < Channels && Base + i < scene.Length; i++)
        {
            var e = Extra(i);
            if (on)
            {
                if (FixtureProfile.IsColorRole(roles[i]) || roles[i] == ChannelRole.Dimmer || (roles[i] == ChannelRole.None && !HasName(i))) scene[Base + i] = 255;
            }
            else scene[Base + i] = roles[i] == ChannelRole.Switch ? (byte)(e?.OffValue ?? 0) : (byte)0;
        }
    }

    /// <summary>Lowest start address where <paramref name="channels"/> channels are still free (1 if none).</summary>
    public static int FreeAddress(IEnumerable<Device> list, int channels)
    {
        var used = new HashSet<int>(list.SelectMany(d => Enumerable.Range(d.Base, d.Channels)));
        for (int a = 0; a <= Dc192Image.Channels - channels; a++)
            if (!Enumerable.Range(a, channels).Any(used.Contains)) return a + 1;
        return 1;
    }

    /// <summary>New device with the layout of <paramref name="like"/> (usually the previous device) or Dimmer + RGB + Strobe.</summary>
    public static Device New(IReadOnlyCollection<Device> list, Device? like = null)
    {
        var d = like?.Copy() ?? new Device { Code = "DRGBS", Channels = 5 };
        d.Id = Guid.NewGuid();
        d.Name = NextName(list, like?.Name);
        d.Address = FreeAddress(list, d.Channels);
        return d;
    }

    /// <summary>
    /// A device made of several parts, e.g. a multibar with 4 heads and a shared speed control: one device per head
    /// plus one for the shared channels, all in one group, on consecutive addresses.
    /// </summary>
    public static List<Device> CreateGroup(IReadOnlyCollection<Device> list, string group, int parts, Block partType, int shared, bool sharedFirst)
    {
        group = string.IsNullOrWhiteSpace(group) ? "Multibar" : group.Trim();
        parts = Math.Clamp(parts, 1, 24);
        shared = Math.Clamp(shared, 0, MaxChannels);
        var outp = new List<Device>();
        Device? ctl = null;
        if (shared > 0)
        {
            string[] names = shared == 1 ? new[] { "Speed" } : new[] { "Modus", "Speed" };
            ctl = new Device { Name = $"{group} Steuerung", Group = group, Channels = shared, Code = new string('-', shared) };
            for (int i = 0; i < Math.Min(names.Length, shared); i++) ctl.Extras.Add(new ChannelExtra { Ch = i, Name = names[i] });
        }
        var heads = new List<Device>();
        for (int i = 1; i <= parts; i++)
        {
            var d = new Device { Name = $"{group} Teil {i}", Group = group };
            d.ApplyPreset(partType);
            heads.Add(d);
        }
        if (ctl != null && sharedFirst) outp.Add(ctl);
        outp.AddRange(heads);
        if (ctl != null && !sharedFirst) outp.Add(ctl);
        int total = outp.Sum(d => d.Channels);
        int a = FreeAddress(list, Math.Min(total, Dc192Image.Channels));
        foreach (var d in outp) { d.Address = a; a += d.Channels; d.Clamp(); }
        return outp;
    }

    /// <summary>Group names in use, sorted.</summary>
    public static List<string> Groups(IEnumerable<Device> list)
        => list.Select(d => d.Group).Where(g => !string.IsNullOrWhiteSpace(g)).Select(g => g!).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(g => g).ToList();

    /// <summary>"PAR 3" → "PAR 4", "Nebelmaschine" → "Nebelmaschine 2"; never a name already in use.</summary>
    public static string NextName(IReadOnlyCollection<Device> list, string? previous)
    {
        bool used(string n) => list.Any(d => string.Equals(d.Name, n, StringComparison.OrdinalIgnoreCase));
        string stem; int n;
        var m = Regex.Match(previous?.Trim() ?? "", @"^(.*?)(\d+)$");
        if (m.Success) { stem = m.Groups[1].Value; n = int.Parse(m.Groups[2].Value) + 1; }
        else if (!string.IsNullOrWhiteSpace(previous)) { stem = previous.Trim() + " "; n = 2; }
        else { stem = "Gerät "; n = list.Count + 1; }
        while (used(stem + n)) n++;
        return stem + n;
    }

    /// <summary>Up to v1.6 the app had 12 fixed 16-channel slots with a channel code each.</summary>
    public static List<Device> FromLegacyProfiles(IReadOnlyList<string> profiles)
    {
        var list = new List<Device>();
        for (int f = 0; f < Math.Min(profiles.Count, Dc192Image.Fixtures); f++)
        {
            var n = FixtureProfile.Normalize(profiles[f]);
            if (n.Length > 0) list.Add(new Device { Name = $"Gerät {f + 1}", Address = f * 16 + 1, Channels = n.Length, Code = n });
        }
        return list;
    }

    // ----- export / import (shared with the iPad app) -----
    private sealed class FileFormat
    {
        [JsonPropertyName("format")] public string Format { get; set; } = "dc192-devices";
        [JsonPropertyName("version")] public int Version { get; set; } = 2;
        [JsonPropertyName("devices")] public List<Device> Devices { get; set; } = new();
    }

    public static string Export(IEnumerable<Device> list)
        => JsonSerializer.Serialize(new FileFormat { Devices = list.ToList() }, new JsonSerializerOptions { WriteIndented = true });

    /// <summary>Like Import, for lists the app exported itself: these may be empty.</summary>
    public static List<Device> ImportOrEmpty(string json) => JsonSerializer.Deserialize<FileFormat>(json)?.Devices.Count == 0 ? new() : Import(json);

    /// <summary>Reads an exported device list (or a bare JSON array of devices).</summary>
    public static List<Device> Import(string json)
    {
        var t = json.TrimStart();
        var list = t.StartsWith("[") ? JsonSerializer.Deserialize<List<Device>>(t) : JsonSerializer.Deserialize<FileFormat>(t)?.Devices;
        if (list == null || list.Count == 0) throw new FormatException("Die Datei enthält keine Geräte.");
        foreach (var d in list)
        {
            if (string.IsNullOrWhiteSpace(d.Name)) d.Name = "Gerät";
            if (d.Id == Guid.Empty) d.Id = Guid.NewGuid();
            d.Clamp();
        }
        return list;
    }
}

/// <summary>Extra settings of one channel: own name, on/off value of a switch, entries of a selection.</summary>
public sealed class ChannelExtra
{
    [JsonPropertyName("ch")] public int Ch { get; set; }
    [JsonPropertyName("name"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Name { get; set; }
    /// <summary>Switch: DMX value when on / off.</summary>
    [JsonPropertyName("on"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? On { get; set; }
    [JsonPropertyName("off"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Off { get; set; }
    /// <summary>Selection: named fixed values.</summary>
    [JsonPropertyName("options"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<ChannelOption>? Options { get; set; }

    [JsonIgnore] public int OnValue => On ?? 255;
    [JsonIgnore] public int OffValue => Off ?? 0;

    public void Clamp()
    {
        if (On != null) On = Math.Clamp(On.Value, 0, 255);
        if (Off != null) Off = Math.Clamp(Off.Value, 0, 255);
        if (Options != null) foreach (var o in Options) { o.Value = Math.Clamp(o.Value, 0, 255); o.Name ??= ""; }
    }

    public ChannelExtra Copy() => new()
    {
        Ch = Ch, Name = Name, On = On, Off = Off,
        Options = Options?.Select(o => new ChannelOption { Name = o.Name, Value = o.Value }).ToList()
    };
}

public sealed class ChannelOption
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("value")] public int Value { get; set; }
}

/// <summary>A device type or building block: channel code plus extras (channel index relative to the block).</summary>
public sealed record Block(string Name, string Code, ChannelExtra[]? Extras = null);
