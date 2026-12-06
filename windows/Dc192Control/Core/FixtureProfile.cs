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

    /// <summary>Writes an RGB colour into the scene values of one fixture according to its roles.</summary>
    public static void ApplyColor(byte[] scene, int fixture, ChannelRole[] roles, byte r, byte g, byte b)
    {
        int o = fixture * 16;
        bool hasW = roles.Contains(ChannelRole.White);
        byte w = 0;
        if (hasW)
        {
            w = Math.Min(r, Math.Min(g, b));
            r -= w; g -= w; b -= w;
        }
        for (int c = 0; c < 16; c++)
        {
            switch (roles[c])
            {
                case ChannelRole.Red: scene[o + c] = r; break;
                case ChannelRole.Green: scene[o + c] = g; break;
                case ChannelRole.Blue: scene[o + c] = b; break;
                case ChannelRole.White: scene[o + c] = w; break;
                case ChannelRole.Amber: scene[o + c] = 0; break;
                case ChannelRole.Dimmer: if (scene[o + c] == 0) scene[o + c] = 255; break;
            }
        }
    }

    /// <summary>Approximate visible colour of a fixture (white and amber mixed in, without dimmer).</summary>
    public static (byte r, byte g, byte b) GetColor(byte[] scene, int fixture, ChannelRole[] roles)
    {
        int o = fixture * 16;
        double r = 0, g = 0, b = 0;
        for (int c = 0; c < 16; c++)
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
