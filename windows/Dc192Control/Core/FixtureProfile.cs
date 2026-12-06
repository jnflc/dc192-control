using System;
using System.Linq;

namespace Dc192Control.Core;

public enum ChannelRole { None, Red, Green, Blue, White, Amber, UV, Dimmer, Strobe }

/// <summary>
/// Channel layout of the lamp on a DC-192 fixture slot (16 channels). Stored only in the app:
/// the console itself knows nothing about colours. Code: one letter per channel starting at channel 1:
/// R G B W A(mber) U(V) D(immer) S(trobe), "-" = other/unused.
/// </summary>
public static class FixtureProfile
{
    public static readonly (string Name, string Code)[] Presets =
    {
        ("Nur Kanäle", ""),
        ("RGB", "RGB"),
        ("RGBW", "RGBW"),
        ("RGBA", "RGBA"),
        ("RGBWA + UV", "RGBWAU"),
        ("Dimmer + RGB", "DRGB"),
        ("Dimmer + RGB + Strobe", "DRGBS"),
        ("Dimmer + Strobe + RGB", "DSRGB"),
        ("RGB + Dimmer + Strobe", "RGBDS"),
        ("Dimmer + RGBW + Strobe", "DRGBWS"),
        ("RGBW + Dimmer + Strobe", "RGBWDS"),
    };

    public static string Normalize(string? code)
        => new string((code ?? "").ToUpperInvariant().Where(c => "RGBWAUDS-.".Contains(c)).Select(c => c == '.' ? '-' : c).Take(16).ToArray());

    public static ChannelRole[] Parse(string? code)
    {
        var roles = new ChannelRole[16];
        var n = Normalize(code);
        for (int i = 0; i < n.Length; i++)
            roles[i] = n[i] switch
            {
                'R' => ChannelRole.Red, 'G' => ChannelRole.Green, 'B' => ChannelRole.Blue, 'W' => ChannelRole.White,
                'A' => ChannelRole.Amber, 'U' => ChannelRole.UV, 'D' => ChannelRole.Dimmer, 'S' => ChannelRole.Strobe,
                _ => ChannelRole.None
            };
        return roles;
    }

    public static string PresetName(string code)
    {
        var n = Normalize(code);
        foreach (var p in Presets) if (p.Code == n) return p.Name;
        return "Eigene Belegung";
    }

    public static bool HasColor(ChannelRole[] r) => r.Contains(ChannelRole.Red) && r.Contains(ChannelRole.Green) && r.Contains(ChannelRole.Blue);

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

    private static bool IsColorRole(ChannelRole r) => r is ChannelRole.Red or ChannelRole.Green or ChannelRole.Blue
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

    /// <summary>Writes an RGB colour into all colour segments of one fixture.</summary>
    public static void ApplyColor(byte[] scene, int fixture, ChannelRole[] roles, byte r, byte g, byte b)
        => ApplyColor(scene, fixture, roles, Segments(roles), r, g, b);

    /// <summary>Writes an RGB colour into the given segments of one fixture. A dimmer at 0 is set to full.</summary>
    public static void ApplyColor(byte[] scene, int fixture, ChannelRole[] roles, int[][] segments, byte r, byte g, byte b)
    {
        int o = fixture * 16;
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
        for (int c = 0; c < 16; c++)
            if (roles[c] == ChannelRole.Dimmer && scene[o + c] == 0) scene[o + c] = 255;
    }

    /// <summary>Approximate visible colour of the first segment of a fixture.</summary>
    public static (byte r, byte g, byte b) GetColor(byte[] scene, int fixture, ChannelRole[] roles)
    {
        var segs = Segments(roles);
        return segs.Length == 0 ? ((byte)0, (byte)0, (byte)0) : GetColor(scene, fixture, roles, segs[0]);
    }

    /// <summary>Approximate visible colour of one segment (white and amber mixed in, without dimmer).</summary>
    public static (byte r, byte g, byte b) GetColor(byte[] scene, int fixture, ChannelRole[] roles, int[] segment)
    {
        int o = fixture * 16;
        double r = 0, g = 0, b = 0;
        foreach (int c in segment)
        {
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
    public static double GetDimmer(byte[] scene, int fixture, ChannelRole[] roles)
    {
        int i = Array.IndexOf(roles, ChannelRole.Dimmer);
        return i < 0 ? 1 : scene[fixture * 16 + i] / 255.0;
    }
}
