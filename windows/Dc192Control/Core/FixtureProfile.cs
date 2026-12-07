using System;
using System.Linq;

namespace Dc192Control.Core;

public enum ChannelRole { None, Red, Green, Blue, White, Amber, UV, Dimmer, Strobe, Switch, Select }

/// <summary>
/// Channel layout of a device (see Device). Stored only in the app:
/// the console itself knows nothing about colours. Code: one letter per channel starting at channel 1:
/// R G B W A(mber) U(V) D(immer) S(trobe), X = switch (on/off value), L = selection of fixed values,
/// "-" = plain 0–255 control. Names, switch values and selection entries are in Device.Extras.
/// </summary>
public static class FixtureProfile
{
    private static ChannelExtra[] Named(params string[] names) => names.Select((n, i) => new ChannelExtra { Ch = i, Name = n }).ToArray();
    private static ChannelExtra[] Fog() => new[] { new ChannelExtra { Ch = 0, Name = "Nebel", On = 255, Off = 0 } };

    /// <summary>Whole device types for the "Typ" menu.</summary>
    public static readonly Block[] Presets =
    {
        new("Nur Kanäle", ""),
        new("Dimmer", "D"),
        new("RGB", "RGB"),
        new("RGBW", "RGBW"),
        new("RGBA", "RGBA"),
        new("RGBWA + UV", "RGBWAU"),
        new("Dimmer + RGB", "DRGB"),
        new("Dimmer + RGB + Strobe", "DRGBS"),
        new("Dimmer + Strobe + RGB", "DSRGB"),
        new("RGB + Dimmer + Strobe", "RGBDS"),
        new("Dimmer + RGBW + Strobe", "DRGBWS"),
        new("RGBW + Dimmer + Strobe", "RGBWDS"),
        new("Nebelmaschine", "X", Fog()),
        new("Nebelmaschine + RGB", "XRGB", Fog()),
        new("Nebelmaschine + Dimmer + RGB", "XDRGB", Fog()),
        new("Moving Head (Pan, Tilt, Dimmer, RGB)", "--DRGB", Named("Pan", "Tilt")),
    };

    /// <summary>Building blocks that can be appended to a device ("Baustein anhängen"), so types can be combined.</summary>
    public static readonly Block[] Blocks =
    {
        new("Helligkeit (Dimmer)", "D"),
        new("RGB", "RGB"),
        new("RGBW", "RGBW"),
        new("RGBA", "RGBA"),
        new("Weiß", "W"),
        new("UV", "U"),
        new("Strobe", "S"),
        new("Nebel (an/aus)", "X", Fog()),
        new("Schalter (an/aus)", "X", new[] { new ChannelExtra { Ch = 0, Name = "Schalter", On = 255, Off = 0 } }),
        new("Regler mit eigenem Namen", "-", Named("Regler")),
        new("Auswahl (feste Werte)", "L", new[] { new ChannelExtra { Ch = 0, Name = "Modus", Options = new() { new() { Name = "Aus", Value = 0 }, new() { Name = "An", Value = 255 } } } }),
        new("Pan + Tilt", "--", Named("Pan", "Tilt")),
    };

    public static string Normalize(string? code)
        => new string((code ?? "").ToUpperInvariant().Where(c => "RGBWAUDSXL-.".Contains(c)).Select(c => c == '.' ? '-' : c).Take(Device.MaxChannels).ToArray());

    /// <summary>Roles for <paramref name="count"/> channels; channels beyond the code are "other".</summary>
    public static ChannelRole[] Parse(string? code, int count = 16)
    {
        var roles = new ChannelRole[count];
        var n = Normalize(code);
        for (int i = 0; i < Math.Min(n.Length, count); i++)
            roles[i] = n[i] switch
            {
                'R' => ChannelRole.Red, 'G' => ChannelRole.Green, 'B' => ChannelRole.Blue, 'W' => ChannelRole.White,
                'A' => ChannelRole.Amber, 'U' => ChannelRole.UV, 'D' => ChannelRole.Dimmer, 'S' => ChannelRole.Strobe,
                'X' => ChannelRole.Switch, 'L' => ChannelRole.Select, _ => ChannelRole.None
            };
        return roles;
    }

    /// <summary>Name of the matching preset, or a generated description such as "Nebel + RGB" or "4× RGBW + Dimmer".</summary>
    public static string TypeName(Device d)
    {
        var n = Normalize(d.Code).TrimEnd('-');
        foreach (var p in Presets)
            if (p.Code.TrimEnd('-') == n && d.Extras.Count(e => !string.IsNullOrWhiteSpace(e.Name)) == (p.Extras?.Length ?? 0) && (p.Extras ?? Array.Empty<ChannelExtra>()).All(e => string.Equals(d.Extra(e.Ch)?.Name, e.Name, StringComparison.OrdinalIgnoreCase)))
                return p.Name;
        return Describe(d);
    }

    public static string Describe(Device d)
    {
        var roles = d.Roles;
        var parts = new System.Collections.Generic.List<string>();
        int plain = 0;
        void flushPlain() { if (plain > 0) parts.Add(plain == 1 ? "1 Kanal" : $"{plain} Kanäle"); plain = 0; }
        for (int c = 0; c < roles.Length; c++)
        {
            var r = roles[c];
            string? name = d.Extra(c)?.Name;
            if (string.IsNullOrWhiteSpace(name)) name = null;
            if (r == ChannelRole.None && name == null) { plain++; continue; }
            flushPlain();
            if (IsColorRole(r))
            {
                var t = "";
                var seen = new System.Collections.Generic.HashSet<ChannelRole>();
                while (c < roles.Length && IsColorRole(roles[c]) && seen.Add(roles[c])) { t += Label(roles[c]); c++; }
                c--;
                parts.Add(t);
                continue;
            }
            parts.Add(name ?? (r switch { ChannelRole.Dimmer => "Dimmer", ChannelRole.Strobe => "Strobe", ChannelRole.Switch => "Schalter", ChannelRole.Select => "Auswahl", _ => "Kanal" }));
        }
        flushPlain();
        if (parts.Count == 0) return "Nur Kanäle";
        // "RGBW + RGBW + RGBW" → "3× RGBW"
        var outp = new System.Collections.Generic.List<string>();
        for (int i = 0; i < parts.Count;)
        {
            int j = i;
            while (j < parts.Count && parts[j] == parts[i]) j++;
            outp.Add(j - i > 1 ? $"{j - i}× {parts[i]}" : parts[i]);
            i = j;
        }
        return string.Join(" + ", outp);
    }

    public static bool HasColor(ChannelRole[] r) => r.Contains(ChannelRole.Red) && r.Contains(ChannelRole.Green) && r.Contains(ChannelRole.Blue);

    /// <summary>Code for a role list, trailing "other" channels left out.</summary>
    public static string Code(ChannelRole[] roles)
        => new string(roles.Select(r => r switch
        {
            ChannelRole.Red => 'R', ChannelRole.Green => 'G', ChannelRole.Blue => 'B', ChannelRole.White => 'W',
            ChannelRole.Amber => 'A', ChannelRole.UV => 'U', ChannelRole.Dimmer => 'D', ChannelRole.Strobe => 'S',
            ChannelRole.Switch => 'X', ChannelRole.Select => 'L', _ => '-'
        }).ToArray()).TrimEnd('-');

    /// <summary>Name shown in the channel layout editor and next to sliders.</summary>
    public static string RoleName(ChannelRole r) => r switch
    {
        ChannelRole.None => "Regler", ChannelRole.Dimmer => "Helligkeit", ChannelRole.Switch => "Schalter (an/aus)",
        ChannelRole.Select => "Auswahl (feste Werte)", _ => LongName(r)
    };

    public static readonly ChannelRole[] AllRoles = (ChannelRole[])Enum.GetValues(typeof(ChannelRole));

    public static string Label(ChannelRole r) => r switch
    {
        ChannelRole.Red => "R", ChannelRole.Green => "G", ChannelRole.Blue => "B", ChannelRole.White => "W",
        ChannelRole.Amber => "A", ChannelRole.UV => "UV", ChannelRole.Dimmer => "Dim", ChannelRole.Strobe => "Str", _ => ""
    };

    public static string LongName(ChannelRole r) => r switch
    {
        ChannelRole.Red => "Rot", ChannelRole.Green => "Grün", ChannelRole.Blue => "Blau", ChannelRole.White => "Weiß",
        ChannelRole.Amber => "Amber", ChannelRole.UV => "UV", ChannelRole.Dimmer => "Dimmer", ChannelRole.Strobe => "Strobe", _ => ""
    };

    public static bool IsColorRole(ChannelRole r) => r is ChannelRole.Red or ChannelRole.Green or ChannelRole.Blue
        or ChannelRole.White or ChannelRole.Amber or ChannelRole.UV;

    /// <summary>
    /// Splits the colour channels into cells/segments (e.g. an LED bar "RGBWRGBW…" has one segment per RGBW group):
    /// a new segment starts whenever a colour role repeats. Only segments with R, G and B are returned.
    /// Dimmer and strobe channels act on the whole fixture and belong to no segment.
    /// </summary>
    public static int[][] Segments(ChannelRole[] roles)
    {
        var segs = new System.Collections.Generic.List<System.Collections.Generic.List<int>>();
        System.Collections.Generic.List<int>? cur = null;
        var seen = new System.Collections.Generic.HashSet<ChannelRole>();
        for (int c = 0; c < roles.Length; c++)
        {
            if (!IsColorRole(roles[c])) continue;
            if (cur == null || seen.Contains(roles[c])) { cur = new(); segs.Add(cur); seen.Clear(); }
            cur.Add(c);
            seen.Add(roles[c]);
        }
        return segs.Where(s => s.Any(c => roles[c] == ChannelRole.Red) && s.Any(c => roles[c] == ChannelRole.Green)
                               && s.Any(c => roles[c] == ChannelRole.Blue)).Select(s => s.ToArray()).ToArray();
    }

    /// <summary>Writes an RGB colour into all colour segments of a device starting at channel <paramref name="baseCh"/> (0-based).</summary>
    public static void ApplyColor(byte[] scene, int baseCh, ChannelRole[] roles, byte r, byte g, byte b)
        => ApplyColor(scene, baseCh, roles, Segments(roles), r, g, b);

    /// <summary>Writes an RGB colour into the given segments of one fixture. A dimmer at 0 is set to full.</summary>
    public static void ApplyColor(byte[] scene, int baseCh, ChannelRole[] roles, int[][] segments, byte r, byte g, byte b)
    {
        int o = baseCh;
        foreach (var seg in segments)
        {
            byte rr = r, gg = g, bb = b, w = 0;
            if (seg.Any(c => roles[c] == ChannelRole.White))
            {
                w = Math.Min(r, Math.Min(g, b));
                rr -= w; gg -= w; bb -= w;
            }
            foreach (int c in seg)
            {
                if (o + c >= scene.Length) continue;
                switch (roles[c])
                {
                    case ChannelRole.Red: scene[o + c] = rr; break;
                    case ChannelRole.Green: scene[o + c] = gg; break;
                    case ChannelRole.Blue: scene[o + c] = bb; break;
                    case ChannelRole.White: scene[o + c] = w; break;
                    case ChannelRole.Amber: scene[o + c] = 0; break;
                }
            }
        }
        for (int c = 0; c < roles.Length && o + c < scene.Length; c++)
            if (roles[c] == ChannelRole.Dimmer && scene[o + c] == 0) scene[o + c] = 255;
    }

    /// <summary>Approximate visible colour of the first segment of a fixture.</summary>
    public static (byte r, byte g, byte b) GetColor(byte[] scene, int baseCh, ChannelRole[] roles)
    {
        var segs = Segments(roles);
        return segs.Length == 0 ? ((byte)0, (byte)0, (byte)0) : GetColor(scene, baseCh, roles, segs[0]);
    }

    /// <summary>Approximate visible colour of one segment (white and amber mixed in, without dimmer).</summary>
    public static (byte r, byte g, byte b) GetColor(byte[] scene, int baseCh, ChannelRole[] roles, int[] segment)
    {
        int o = baseCh;
        double r = 0, g = 0, b = 0;
        foreach (int c in segment)
        {
            if (o + c >= scene.Length) continue;
            double v = scene[o + c];
            switch (roles[c])
            {
                case ChannelRole.Red: r += v; break;
                case ChannelRole.Green: g += v; break;
                case ChannelRole.Blue: b += v; break;
                case ChannelRole.White: r += v; g += v; b += v; break;
                case ChannelRole.Amber: r += v; g += v * 0.75; break;
            }
        }
        static byte C(double x) => (byte)Math.Clamp(Math.Round(x), 0, 255);
        return (C(r), C(g), C(b));
    }

    /// <summary>Dimmer level 0..1 (1 when the lamp has no dimmer channel).</summary>
    public static double GetDimmer(byte[] scene, int baseCh, ChannelRole[] roles)
    {
        int i = Array.IndexOf(roles, ChannelRole.Dimmer);
        return i < 0 || baseCh + i >= scene.Length ? 1 : scene[baseCh + i] / 255.0;
    }
}
