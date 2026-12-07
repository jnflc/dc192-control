using System;
using System.IO;
using System.Text;

namespace Dc192Control.Core;

/// <summary>
/// A bridge firmware file (the "app" image, not the merged one). Version and board come from the marker
/// "DC192-FW:&lt;version&gt;:&lt;board&gt;;" that the firmware (3.3+) carries. The app ships the firmware it was built with.
/// </summary>
public sealed record FirmwareFile(byte[] Data, string Version, string Board, string Source)
{
    private static readonly byte[] Marker = Encoding.ASCII.GetBytes("DC192-FW:");

    public static FirmwareFile Parse(byte[] data, string source)
    {
        if (data.Length < 4096 || data[0] != 0xE9)
            throw new FormatException("Das ist keine ESP32-Firmware.");
        if (data.Length > 0x9000 && data[0x8000] == 0xAA && data[0x8001] == 0x50)
            throw new FormatException("Das ist das komplette Abbild für den USB-Flash („…-merged.bin“). Für das Update über die App die Datei „…-app.bin“ nehmen.");
        int i = data.AsSpan().IndexOf(Marker);
        if (i < 0) throw new FormatException("Das ist keine DC-192-Bridge-Firmware ab Version 3.3.");
        int end = Array.IndexOf(data, (byte)';', i, Math.Min(64, data.Length - i));
        if (end < 0) throw new FormatException("Versionskennung der Firmware unvollständig.");
        var parts = Encoding.ASCII.GetString(data, i + Marker.Length, end - i - Marker.Length).Split(':');
        if (parts.Length != 2) throw new FormatException("Versionskennung der Firmware unlesbar.");
        return new FirmwareFile(data, parts[0], parts[1], source);
    }

    /// <summary>The firmware shipped with the app for "c3" or "s3", or null if this build has none.</summary>
    public static FirmwareFile? Bundled(string board)
    {
        if (board == "") return null;
        var path = Path.Combine(AppContext.BaseDirectory, "Firmware", $"dc192-bridge-{board}.bin");
        try { return File.Exists(path) ? Parse(File.ReadAllBytes(path), "in der App enthalten") : null; }
        catch { return null; }
    }

    public static string BoardKey(BridgeStatus st)
        => st.BoardKey != "" ? st.BoardKey : st.Board.Contains("C3") ? "c3" : st.Board.Contains("S3") ? "s3" : "";

    public static string BoardName(string key) => key switch { "c3" => "ESP32-C3", "s3" => "ESP32-S3", _ => key };

    /// <summary>Compares "3.2.0"-style versions; unreadable ones count as oldest.</summary>
    public static int Compare(string a, string b)
    {
        System.Version.TryParse(a, out var va);
        System.Version.TryParse(b, out var vb);
        return (va ?? new System.Version(0, 0)).CompareTo(vb ?? new System.Version(0, 0));
    }
}
