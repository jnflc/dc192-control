using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace Dc192Control.Core;

/// <summary>A serial port with what Windows knows about the USB device behind it. Listing opens no port.</summary>
public sealed record UsbPort(string Name, string Label, int Vid, int Pid)
{
    /// <summary>The ESP32's own USB connector (USB-Serial/JTAG), not a USB-UART chip on the board.</summary>
    public bool NativeEsp => Vid == 0x303A && Pid == 0x1001;

    public override string ToString() => $"{Name} – {Label}";

    public static List<UsbPort> List()
    {
        var known = new Dictionary<string, UsbPort>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var usb = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\USB");
            foreach (var dev in usb?.GetSubKeyNames() ?? Array.Empty<string>())
            {
                if (!dev.StartsWith("VID_", StringComparison.OrdinalIgnoreCase) || dev.Length < 17) continue;
                int vid, pid;
                try { vid = Convert.ToInt32(dev.Substring(4, 4), 16); pid = Convert.ToInt32(dev.Substring(13, 4), 16); }
                catch (FormatException) { continue; }
                using var dk = usb!.OpenSubKey(dev);
                foreach (var inst in dk?.GetSubKeyNames() ?? Array.Empty<string>())
                {
                    using var pk = dk!.OpenSubKey(inst + @"\Device Parameters");
                    if (pk?.GetValue("PortName") is not string name) continue;
                    var p = new UsbPort(name, Describe(vid, pid), vid, pid);
                    // Windows remembers unplugged devices; a COM number may be listed twice. Prefer the ESP entry only
                    // as a label, the chip itself is always checked before writing.
                    if (!known.TryGetValue(name, out var old) || (!old.NativeEsp && p.NativeEsp)) known[name] = p;
                }
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        return SerialPort.GetPortNames().Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(n => known.TryGetValue(n, out var p) ? p : new UsbPort(n, "anderes Gerät", 0, 0))
            .OrderByDescending(p => p.NativeEsp).ThenBy(p => p.Name.Length).ThenBy(p => p.Name).ToList();
    }

    private static string Describe(int vid, int pid) => (vid, pid) switch
    {
        (0x303A, 0x1001) => "ESP32 (direkt per USB)",
        (0x303A, _) => "Espressif-Gerät",
        (0x1A86, _) => "USB-Seriell-Chip CH34x",
        (0x10C4, _) => "USB-Seriell-Chip CP210x",
        (0x0403, _) => "USB-Seriell-Chip FTDI",
        _ => $"USB-Gerät {vid:X4}:{pid:X4}",
    };
}

/// <summary>Everything a blank board needs: bootloader, partition table, boot selector and the firmware itself.</summary>
public sealed class FirmwareSet
{
    public required FirmwareFile App { get; init; }
    public required IReadOnlyList<(uint Offset, byte[] Data, string Name)> Parts { get; init; }
    /// <summary>Flash size the partition table needs.</summary>
    public required long FlashNeeded { get; init; }

    public const uint NvsOffset = 0x9000, NvsSize = 0x5000;

    public static FirmwareSet? Bundled(string board)
    {
        var app = FirmwareFile.Bundled(board);
        var dir = Path.Combine(AppContext.BaseDirectory, "Firmware");
        string bl = Path.Combine(dir, $"dc192-bridge-{board}-bootloader.bin"), pt = Path.Combine(dir, $"dc192-bridge-{board}-partitions.bin");
        if (app == null || !File.Exists(bl) || !File.Exists(pt)) return null;
        return Create(app, File.ReadAllBytes(bl), File.ReadAllBytes(pt));
    }

    public static FirmwareSet Create(FirmwareFile app, byte[] bootloader, byte[] partitions)
    {
        if (bootloader.Length < 1024 || bootloader.Length > 0x8000 || bootloader[0] != 0xE9) throw new FormatException("Bootloader-Datei ungültig.");
        if (partitions.Length < 64 || partitions.Length > 0x1000 || partitions[0] != 0xAA || partitions[1] != 0x50) throw new FormatException("Partitionstabelle ungültig.");
        long need = 0;
        for (int i = 0; i + 32 <= partitions.Length && partitions[i] == 0xAA && partitions[i + 1] == 0x50; i += 32)
            need = Math.Max(need, (long)BitConverter.ToUInt32(partitions, i + 4) + BitConverter.ToUInt32(partitions, i + 8));
        return new FirmwareSet
        {
            App = app, FlashNeeded = need,
            Parts = new (uint, byte[], string)[]
            {
                (0x0, bootloader, "Bootloader"), (0x8000, partitions, "Partitionstabelle"),
                (0xE000, BootSelector(), "Startauswahl"), (0x10000, app.Data, "Firmware"),
            },
        };
    }

    /// <summary>otadata that starts the first app slot (same content as Arduino's boot_app0.bin).</summary>
    public static byte[] BootSelector()
    {
        var d = new byte[0x2000];
        Array.Fill(d, (byte)0xFF);
        new byte[] { 1, 0, 0, 0 }.CopyTo(d, 0);
        new byte[] { 0x9A, 0x98, 0x43, 0x47 }.CopyTo(d, 28);
        new byte[4].CopyTo(d, 0x1000);
        return d;
    }
}

/// <summary>Byte transport to the chip; a real serial port or a simulation in tests.</summary>
public interface IEspPort : IDisposable
{
    bool NativeEsp { get; }
    void Write(byte[] data);
    /// <summary>Waits up to timeoutMs for data; returns 0 on timeout.</summary>
    int Read(byte[] buffer, int timeoutMs);
    void SetLines(bool dtr, bool rts);
    void SetBaud(int baud);
    void Discard();
}

public sealed class EspSerialPort : IEspPort
{
    private readonly SerialPort _p;
    public bool NativeEsp { get; }

    public EspSerialPort(UsbPort port)
    {
        NativeEsp = port.NativeEsp;
        _p = new SerialPort(port.Name, 115200) { DtrEnable = false, RtsEnable = false, WriteTimeout = 3000, ReadBufferSize = 16384 };
        _p.Open();
    }

    public void Write(byte[] data) => _p.Write(data, 0, data.Length);

    public int Read(byte[] buffer, int timeoutMs)
    {
        _p.ReadTimeout = Math.Max(1, timeoutMs);
        try { return _p.Read(buffer, 0, buffer.Length); }
        catch (TimeoutException) { return 0; }
    }

    public void SetLines(bool dtr, bool rts)
    {
        _p.RtsEnable = rts;
        _p.DtrEnable = dtr;   // last: Windows' usbser driver sends RTS only together with a DTR request
    }

    public void SetBaud(int baud) => _p.BaudRate = baud;
    public void Discard() { try { _p.DiscardInBuffer(); } catch (IOException) { } }
    public void Dispose() { try { _p.Dispose(); } catch (IOException) { } }
}

public sealed record EspChip(string Board, string Mac, long FlashSize, bool Locked);

/// <summary>
/// First installation over USB: talks to the loader in the chip's ROM (documented by Espressif as the "serial
/// protocol"), so it works on blank boards. Supports ESP32-C3 and ESP32-S3. All calls block; use Task.Run.
/// </summary>
public sealed class EspRomLoader : IDisposable
{
    private const byte FlashBegin = 0x02, FlashData = 0x03, Sync = 0x08, WriteReg = 0x09, ReadReg = 0x0A,
                       SpiSetParams = 0x0B, SpiAttach = 0x0D, ChangeBaud = 0x0F, SpiFlashMd5 = 0x13, SecurityInfo = 0x14;
    private const int BlockSize = 0x400, UartBaud = 460800;

    private readonly IEspPort _port;
    private readonly byte[] _buf = new byte[4096];
    private int _bufPos, _bufLen;
    private string _board = "";

    public EspRomLoader(IEspPort port) => _port = port;
    public void Dispose() => _port.Dispose();

    public sealed class LoaderException : Exception
    {
        public LoaderException(string m) : base(m) { }
    }

    // ---- connect ----

    /// <summary>Starts the ROM loader and identifies the chip.</summary>
    public EspChip Connect(CancellationToken ct = default)
    {
        bool ok = TrySync(ct);              // already in download mode (BOOT held while plugging in)
        for (int i = 0; i < 4 && !ok; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (_port.NativeEsp) ResetToLoaderUsb(); else ResetToLoaderUart();
            ok = TrySync(ct);
        }
        if (!ok)
            throw new LoaderException("Der ESP32 antwortet nicht. Ausstecken, BOOT-Taste gedrückt halten, wieder einstecken, BOOT loslassen und noch einmal versuchen.");

        var (board, locked) = Identify();
        _board = board;
        if (board == "") throw new LoaderException("Das ist kein ESP32-C3 oder ESP32-S3. Es wurde nichts geschrieben.");
        if (_port.NativeEsp) DisableWatchdogs();

        uint m0 = Read32(board == "c3" ? 0x60008844u : 0x60007044u), m1 = Read32(board == "c3" ? 0x60008848u : 0x60007048u);
        string mac = string.Join(":", new[] { m1 >> 8, m1, m0 >> 24, m0 >> 16, m0 >> 8, m0 }.Select(x => ((byte)x).ToString("X2")));

        Check(SpiAttach, new byte[8], "Flash-Speicher ansprechen");
        long size = FlashSize();
        return new EspChip(board, mac, size, locked);
    }

    private bool TrySync(CancellationToken ct)
    {
        var d = new byte[36];
        new byte[] { 0x07, 0x07, 0x12, 0x20 }.CopyTo(d, 0);
        Array.Fill(d, (byte)0x55, 4, 32);
        for (int i = 0; i < 5; i++)
        {
            ct.ThrowIfCancellationRequested();
            ClearInput();
            try
            {
                Send(Sync, d, 0);
                if (Receive(Sync, 150) == null) continue;
                while (Receive(Sync, 60) != null) { }   // the ROM answers a sync eight times
                return true;
            }
            catch (TimeoutException) { }                // nobody reads on the other side
        }
        return false;
    }

    private void ResetToLoaderUsb()
    {
        _port.SetLines(false, false); Thread.Sleep(100);
        _port.SetLines(true, false); Thread.Sleep(100);
        _port.SetLines(true, true);                     // through (1,1), not (0,0)
        _port.SetLines(false, true); Thread.Sleep(100);
        _port.SetLines(false, false); Thread.Sleep(150);
    }

    private void ResetToLoaderUart()
    {
        _port.SetLines(false, true); Thread.Sleep(100); // EN low
        _port.SetLines(true, true);
        _port.SetLines(true, false); Thread.Sleep(50);  // IO0 low while EN rises
        _port.SetLines(false, false); Thread.Sleep(100);
    }

    private (string Board, bool Locked) Identify()
    {
        byte[]? info = null;
        try { info = Check(SecurityInfo, Array.Empty<byte>(), "Chip erkennen").Data; }
        catch (LoaderException) { ClearInput(); }       // ESP32 and other old chips do not know the command
        bool locked = info is { Length: >= 5 } && ((info[0] & 0x05) != 0 || BitCount(info[4]) % 2 == 1); // secure boot / secure download / flash encryption
        if (info is { Length: >= 16 })
            return (BitConverter.ToUInt32(info, 12) switch { 5 => "c3", 9 => "s3", _ => "" }, locked);
        uint magic = Read32(0x40001000);
        return (magic switch { 0x6921506F or 0x1B31506F or 0x4881606F or 0x4361606F => "c3", 0x9 => "s3", _ => "" }, locked);
    }

    private static int BitCount(byte b) => System.Numerics.BitOperations.PopCount(b);

    /// <summary>On the native USB port the watchdogs keep running in the loader and would reset the chip while writing.</summary>
    private void DisableWatchdogs()
    {
        bool c3 = _board == "c3";
        uint rtc = 0x60008000, wp = rtc + (c3 ? 0xA8u : 0xB0u), cfg0 = rtc + (c3 ? 0x90u : 0x98u), swd = rtc + (c3 ? 0xACu : 0xB4u), swdWp = rtc + (c3 ? 0xB0u : 0xB8u);
        Write32(wp, 0x50D83AA1); Write32(cfg0, 0); Write32(wp, 0);
        Write32(swdWp, 0x8F1D312A); Write32(swd, Read32(swd) | 0x80000000); Write32(swdWp, 0);
    }

    /// <summary>Flash size from the chip's JEDEC ID (last byte = log2 of the size).</summary>
    private long FlashSize()
    {
        const uint spi = 0x60002000, usr = spi + 0x18, usr2 = spi + 0x20, miso = spi + 0x28, w0 = spi + 0x58;
        uint oldUsr = Read32(usr), oldUsr2 = Read32(usr2);
        Write32(miso, 23);
        Write32(usr, 1u << 31 | 1u << 28);
        Write32(usr2, 7u << 28 | 0x9F);
        Write32(w0, 0);
        Write32(spi, 1u << 18);
        for (int i = 0; (Read32(spi) & 1u << 18) != 0; i++)
            if (i > 20) throw new LoaderException("Der Flash-Speicher des Boards antwortet nicht.");
        uint id = Read32(w0);
        Write32(usr, oldUsr); Write32(usr2, oldUsr2);
        int log = (int)(id >> 16 & 0xFF);
        if (log is >= 0x32 and <= 0x3A) log -= 0x20;        // some makers count from 0x32 = 256 KB
        else if (log is >= 0x20 and <= 0x22) log -= 6;      // … or 0x20 = 64 MB
        return log is >= 18 and <= 28 ? 1L << log : 0;
    }

    // ---- install ----

    /// <summary>Writes all parts and compares their MD5 with the chip's. Settings (NVS) stay unless eraseSettings.</summary>
    public void Install(EspChip chip, FirmwareSet set, bool eraseSettings, IProgress<(double Done, string Step)>? progress = null, CancellationToken ct = default)
    {
        if (set.App.Board != chip.Board) throw new LoaderException($"Die Firmware ist für {FirmwareFile.BoardName(set.App.Board)}, das Board ist ein {FirmwareFile.BoardName(chip.Board)}.");
        if (chip.Locked) throw new LoaderException("Dieses Board ist gesperrt (Secure Boot oder Flash-Verschlüsselung). Es wurde nichts geschrieben.");
        if (chip.FlashSize == 0) throw new LoaderException("Die Größe des Flash-Speichers ließ sich nicht lesen. Es wurde nichts geschrieben.");
        if (chip.FlashSize < set.FlashNeeded)
            throw new LoaderException($"Der Flash-Speicher ist zu klein: {chip.FlashSize >> 20} MB vorhanden, {set.FlashNeeded >> 20} MB nötig. Es wurde nichts geschrieben.");
        ushort id = (ushort)(chip.Board == "c3" ? 5 : 9);
        foreach (var p in set.Parts.Where(p => p.Data[0] == 0xE9))
            if (BitConverter.ToUInt16(p.Data, 12) != id) throw new LoaderException($"{p.Name} passt nicht zum Chip. Es wurde nichts geschrieben.");

        if (!_port.NativeEsp) SwitchBaud();
        Check(SpiSetParams, Words(0, (uint)chip.FlashSize, 0x10000, 0x1000, 0x100, 0xFFFF), "Flash-Speicher einstellen");

        var parts = set.Parts.ToList();
        if (eraseSettings)
        {
            var empty = new byte[FirmwareSet.NvsSize];
            Array.Fill(empty, (byte)0xFF);
            parts.Insert(2, (FirmwareSet.NvsOffset, empty, "Einstellungen"));
        }
        double total = parts.Sum(p => (double)p.Data.Length), done = 0;
        foreach (var (offset, data, name) in parts)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report((done / total, data.Length > 200_000 ? $"{name}: Speicher löschen …" : $"{name} schreiben …"));
            uint blocks = (uint)((data.Length + BlockSize - 1) / BlockSize);
            Check(FlashBegin, Words((uint)data.Length, blocks, BlockSize, offset, 0), $"{name}: Speicher löschen", 10_000 + data.Length / 25);
            for (uint b = 0; b < blocks; b++)
            {
                ct.ThrowIfCancellationRequested();
                var block = new byte[BlockSize];
                Array.Fill(block, (byte)0xFF);
                int at = (int)b * BlockSize, n = Math.Min(BlockSize, data.Length - at);
                Array.Copy(data, at, block, 0, n);
                WriteBlock(block, b, name);
                done += n;
                if (b % 16 == 0) progress?.Report((done / total, $"{name} schreiben …"));
            }
            progress?.Report((done / total, $"{name} prüfen …"));
            var md5 = Check(SpiFlashMd5, Words(offset, (uint)data.Length, 0, 0), $"{name} prüfen", 10_000 + data.Length / 50).Data;
            var want = MD5.HashData(data);
            bool same = md5.Length >= 32 ? Encoding.ASCII.GetString(md5, 0, 32).Equals(Convert.ToHexString(want), StringComparison.OrdinalIgnoreCase)
                                         : md5.AsSpan().SequenceEqual(want);
            if (!same) throw new LoaderException($"{name}: Die Prüfsumme stimmt nicht. Bitte noch einmal installieren, am besten mit einem anderen USB-Kabel.");
        }
        progress?.Report((1, "Fertig"));
    }

    private void WriteBlock(byte[] block, uint seq, string name)
    {
        var d = new byte[16 + block.Length];
        Words((uint)block.Length, seq, 0, 0).CopyTo(d, 0);
        block.CopyTo(d, 16);
        uint chk = 0xEF;
        foreach (var x in block) chk ^= x;
        for (int tries = 1; ; tries++)
        {
            try { Check(FlashData, d, $"{name} schreiben", 5000, chk); return; }
            catch (LoaderException) when (tries < 3) { ClearInput(); }
        }
    }

    private void SwitchBaud()
    {
        Check(ChangeBaud, Words(UartBaud, 0), "Geschwindigkeit umstellen");
        _port.SetBaud(UartBaud);
        Thread.Sleep(60);
        ClearInput();
    }

    /// <summary>Starts the new firmware. The native USB port needs a watchdog reset: after a start with BOOT held, a
    /// normal reset would end up in the loader again.</summary>
    public void Restart()
    {
        if (!_port.NativeEsp)
        {
            _port.SetLines(false, true); Thread.Sleep(100);
            _port.SetLines(false, false);
            return;
        }
        uint rtc = 0x60008000, wp = rtc + (_board == "c3" ? 0xA8u : 0xB0u), cfg0 = rtc + (_board == "c3" ? 0x90u : 0x98u);
        try
        {
            if (_board == "s3") Write32(0x6000812C, Read32(0x6000812C) & ~1u);  // do not force download mode
            Write32(wp, 0x50D83AA1);
            Write32(cfg0 + 4, 2000);
            Write32(cfg0, 1u << 31 | 5u << 28 | 1u << 8 | 2);
            Write32(wp, 0);
            Thread.Sleep(500);
        }
        catch (Exception ex) when (ex is LoaderException or IOException or InvalidOperationException or TimeoutException or UnauthorizedAccessException) { } // already restarting
    }

    // ---- protocol ----

    private uint Read32(uint addr) => Check(ReadReg, Words(addr), "Register lesen").Value;
    private void Write32(uint addr, uint value) => Check(WriteReg, Words(addr, value, 0xFFFFFFFF, 0), "Register schreiben");

    private static byte[] Words(params uint[] w)
    {
        var d = new byte[w.Length * 4];
        for (int i = 0; i < w.Length; i++) BitConverter.TryWriteBytes(d.AsSpan(i * 4), w[i]);
        return d;
    }

    private (uint Value, byte[] Data) Check(byte op, byte[] data, string what, int timeoutMs = 3000, uint chk = 0)
    {
        try { Send(op, data, chk); }
        catch (TimeoutException) { throw new LoaderException($"{what}: Verbindung zum Board verloren."); }
        var r = Receive(op, timeoutMs) ?? throw new LoaderException($"{what}: keine Antwort vom Board.");
        // The ROM appends four status bytes: error flag, reason, two reserved.
        int n = r.Data.Length - 4;
        if (n < 0) throw new LoaderException($"{what}: unvollständige Antwort.");
        if (r.Data[n] != 0) throw new LoaderException($"{what}: vom Board abgelehnt (Fehler 0x{r.Data[n + 1]:X2}).");
        return (r.Value, r.Data[..n]);
    }

    private void Send(byte op, byte[] data, uint chk)
    {
        var p = new List<byte>(data.Length + 16) { 0xC0 };
        void Add(byte b)
        {
            if (b == 0xC0) { p.Add(0xDB); p.Add(0xDC); }
            else if (b == 0xDB) { p.Add(0xDB); p.Add(0xDD); }
            else p.Add(b);
        }
        Add(0); Add(op); Add((byte)data.Length); Add((byte)(data.Length >> 8));
        for (int i = 0; i < 32; i += 8) Add((byte)(chk >> i));
        foreach (var b in data) Add(b);
        p.Add(0xC0);
        _port.Write(p.ToArray());
    }

    /// <summary>Next answer to op, or null on timeout. Other packets and boot messages are skipped.</summary>
    private (uint Value, byte[] Data)? Receive(byte op, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        List<byte>? pkt = null;
        bool esc = false;
        while (true)
        {
            if (_bufPos >= _bufLen)
            {
                int left = timeoutMs - (int)sw.ElapsedMilliseconds;
                if (left <= 0) return null;
                _bufPos = 0;
                _bufLen = _port.Read(_buf, left);
                if (_bufLen == 0) continue;
            }
            byte b = _buf[_bufPos++];
            if (b == 0xC0)
            {
                if (pkt is { Count: >= 8 } && pkt[0] == 1 && pkt[1] == op)
                {
                    var a = pkt.ToArray();
                    return (BitConverter.ToUInt32(a, 4), a[8..]);
                }
                pkt = new List<byte>();
                esc = false;
            }
            else if (pkt != null)
            {
                if (esc) { pkt.Add(b == 0xDC ? (byte)0xC0 : b == 0xDD ? (byte)0xDB : b); esc = false; }
                else if (b == 0xDB) esc = true;
                else pkt.Add(b);
            }
        }
    }

    private void ClearInput() { _bufPos = _bufLen = 0; _port.Discard(); }
}
