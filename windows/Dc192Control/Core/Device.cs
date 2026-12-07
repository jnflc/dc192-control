using System;
using System.Collections.Generic;
using System.Linq;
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

    [JsonIgnore] public int Base => Address - 1;
    [JsonIgnore] public int LastAddress => Address + Channels - 1;
    [JsonIgnore] public ChannelRole[] Roles => FixtureProfile.Parse(Code, Channels);
    [JsonIgnore] public string TypeName => FixtureProfile.PresetName(Code);
    [JsonIgnore] public string ChannelText => Channels == 1 ? $"DMX {Address}" : $"DMX {Address}–{LastAddress}";

    public bool Overlaps(Device o) => o.Id != Id && Address <= o.LastAddress && o.Address <= LastAddress;

    public void Clamp()
    {
        Code = FixtureProfile.Normalize(Code);
        Channels = Math.Clamp(Channels, 1, MaxChannels);
        Address = Math.Clamp(Address, 1, Dc192Image.Channels - Channels + 1);
    }

    public Device Copy() => (Device)MemberwiseClone();

    /// <summary>Lowest start address where <paramref name="channels"/> channels are still free (1 if none).</summary>
    public static int FreeAddress(IEnumerable<Device> list, int channels)
    {
        var used = new HashSet<int>(list.SelectMany(d => Enumerable.Range(d.Base, d.Channels)));
        for (int a = 0; a <= Dc192Image.Channels - channels; a++)
            if (!Enumerable.Range(a, channels).Any(used.Contains)) return a + 1;
        return 1;
    }

    public static Device New(IReadOnlyCollection<Device> list)
    {
        const string code = "DRGBS";
        return new Device { Name = $"Gerät {list.Count + 1}", Code = code, Channels = code.Length, Address = FreeAddress(list, code.Length) };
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
        [JsonPropertyName("version")] public int Version { get; set; } = 1;
        [JsonPropertyName("devices")] public List<Device> Devices { get; set; } = new();
    }

    public static string Export(IEnumerable<Device> list)
        => JsonSerializer.Serialize(new FileFormat { Devices = list.ToList() }, new JsonSerializerOptions { WriteIndented = true });

    /// <summary>Reads an exported device list (or a bare JSON array of devices).</summary>
    public static List<Device> Import(string json)
    {
        var t = json.TrimStart();
        var list = t.StartsWith("[") ? JsonSerializer.Deserialize<List<Device>>(t) : JsonSerializer.Deserialize<FileFormat>(t)?.Devices;
        if (list == null || list.Count == 0) throw new FormatException("Die Datei enthält keine Geräte.");
        foreach (var d in list)
        {
            if (string.IsNullOrWhiteSpace(d.Name)) d.Name = "Gerät";
            d.Clamp();
        }
        return list;
    }
}
