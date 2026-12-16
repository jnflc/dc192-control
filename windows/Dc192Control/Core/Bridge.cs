using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO.Ports;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Dc192Control.Core;

public sealed record BridgeStatus(
    string Firmware, bool ImageValid, int RxPackets, bool RxComplete, int RxIdleMs,
    int TxState, int TxPos, int TxTotal, string Wifi, string Ip, string Ssid,
    string Board = "", string Ble = "", string BleName = "", string Host = "",
    string WifiError = "", int Rssi = 0, int UptimeS = 0, int Heap = 0, string Reset = "", string ApIp = "",
    string BoardKey = "", bool Ota = false)
{
    /// <summary>Raw JSON as sent by the bridge (for the diagnostics view).</summary>
    public string Raw { get; init; } = "";

    public static BridgeStatus Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        string S(string k) => r.TryGetProperty(k, out var v) ? v.ToString() : "";
        int I(string k) => r.TryGetProperty(k, out var v) && v.TryGetInt32(out var x) ? x : 0;
        bool B(string k) => r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.True;
        return new BridgeStatus(S("fw"), B("image_valid"), I("rx_packets"), B("rx_complete"), I("rx_idle_ms"),
            I("tx_state"), I("tx_pos"), I("tx_total"), S("wifi"), S("ip"), S("ssid"),
            S("board"), S("ble"), S("ble_name"), S("host"),
            S("wifi_error"), I("rssi"), I("uptime_s"), I("heap"), S("reset"), S("ap_ip"), S("board_key"), B("ota")) { Raw = json };
    }
}

public sealed record WifiNetwork(string Ssid, int Rssi, int Channel, bool Open)
{
    public override string ToString() => $"{Ssid}  ({Rssi} dBm, Kanal {Channel}{(Open ? ", offen" : "")})";

    public static List<WifiNetwork> ParseList(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.EnumerateArray().Select(e => new WifiNetwork(
            e.GetProperty("ssid").GetString() ?? "", e.GetProperty("rssi").GetInt32(),
            e.GetProperty("ch").GetInt32(), e.GetProperty("open").GetBoolean())).ToList();
    }
}

/// <summary>Connection to the bridge: USB serial, Bluetooth LE or WLAN/HTTP.</summary>
public interface IBridge : IDisposable
{
    string Description { get; }
    Task<BridgeStatus> GetStatusAsync(CancellationToken ct = default);
    Task ResetReceiveAsync(CancellationToken ct = default);
    Task<byte[]> GetImageAsync(IProgress<double>? progress = null, CancellationToken ct = default);
    Task PutImageAsync(byte[] image, IProgress<double>? progress = null, CancellationToken ct = default);
    /// <summary>Starts sending the image to the console; null = the pause configured in the bridge.</summary>
    Task StartSendAsync(int? gapMs = null, CancellationToken ct = default);
    Task AbortSendAsync(CancellationToken ct = default);
    Task SendMidiAsync(byte[] bytes, CancellationToken ct = default);
    /// <summary>Call every few seconds while the live page is open: prepares and holds the bridge's low-latency mode
    /// (WLAN, firmware 3.4+). Returns true while it is active.</summary>
    Task<bool> KeepLiveAsync(CancellationToken ct = default) => Task.FromResult(false);
    Task SetWifiAsync(string ssid, string password, CancellationToken ct = default);
    /// <summary>All bridge settings (firmware 3+), see firmware/src/config.cpp.</summary>
    Task<JsonElement> GetConfigAsync(CancellationToken ct = default);
    /// <summary>Stores settings; throws with the bridge's messages if a value is rejected.</summary>
    Task SetConfigAsync(IReadOnlyList<KeyValuePair<string, string>> values, CancellationToken ct = default);
    Task RestartAsync(CancellationToken ct = default);
    /// <summary>Event log of the bridge (firmware 3.2+).</summary>
    Task<string> GetLogAsync(CancellationToken ct = default);
    /// <summary>WLAN networks the bridge can see (firmware 3.2+).</summary>
    Task<List<WifiNetwork>> ScanWifiAsync(CancellationToken ct = default);
    /// <summary>Writes new firmware into the bridge (firmware 3.3+); the bridge restarts afterwards.</summary>
    Task UpdateFirmwareAsync(byte[] firmware, IProgress<double>? progress = null, CancellationToken ct = default);
}

/// <summary>Line-based command protocol of the bridge (USB serial console and Bluetooth LE).</summary>
public abstract class LineBridge : IBridge
{
    private readonly StringBuilder _rx = new();
    private readonly object _lock = new();
    private readonly List<(Func<string, bool> match, TaskCompletionSource<string> tcs)> _waiters = new();
    private readonly SemaphoreSlim _cmd = new(1, 1);
    private Action<string>? _collector;

    public event Action<string>? LineReceived;
    public abstract string Description { get; }
    /// <summary>Sends raw text (the caller adds the line end).</summary>
    protected abstract Task WriteAsync(string text, CancellationToken ct);
    /// <summary>Factor for timeouts (Bluetooth is slower than USB).</summary>
    protected virtual double TimeoutScale => 1;

    /// <summary>Feed received text into the line parser.</summary>
    protected void OnText(string chunk)
    {
        List<string> lines = new();
        lock (_lock)
        {
            _rx.Append(chunk);
            while (true)
            {
                var s = _rx.ToString();
                int i = s.IndexOf('\n');
                if (i < 0) break;
                lines.Add(s[..i].TrimEnd('\r'));
                _rx.Remove(0, i + 1);
            }
        }
        foreach (var l in lines) Dispatch(l);
    }

    // Received bytes of a connection that carries binary blocks (Bluetooth): lines, and after "# IMGB <n>" n bytes of data.
    private readonly List<byte> _line = new();
    private byte[]? _block;
    private int _blockAt;
    private IProgress<double>? _blockProgress;

    protected void OnBytes(byte[] data)
    {
        int i = 0;
        while (i < data.Length)
        {
            if (_block is { } b && _blockAt < b.Length)
            {
                int n = Math.Min(b.Length - _blockAt, data.Length - i);
                Array.Copy(data, i, b, _blockAt, n);
                i += n;
                _blockAt += n;
                _blockProgress?.Report(_blockAt / (double)b.Length);
                continue;
            }
            byte c = data[i++];
            if (c != (byte)'\n') { _line.Add(c); continue; }
            var line = Encoding.UTF8.GetString(_line.ToArray()).TrimEnd('\r');
            _line.Clear();
            if (line == $"# IMGB {Dc192Image.Size}") { _blockAt = 0; _block = new byte[Dc192Image.Size]; }
            else Dispatch(line);
        }
    }

    /// <summary>Whether the connection can carry binary blocks (see OnBytes); they need half the data of the hex lines.</summary>
    protected virtual bool CanSendBlocks => false;
    protected virtual Task WriteAsync(byte[] data, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>Largest binary block of the bridge, 0 = only hex lines (firmware before 4.0). Asked before each transfer
    /// because the firmware may have been replaced in the meantime.</summary>
    private async Task<int> BlockSizeAsync(CancellationToken ct)
    {
        if (!CanSendBlocks) return 0;
        var r = await CommandAsync("BIN", l => l.StartsWith("# OK bin ") || l.StartsWith("# ERR unknown"), 3000, ct);
        return r.StartsWith("# OK bin ") && int.TryParse(r[9..], out int n) && n >= 128 ? Math.Min(n, 2048) / 128 * 128 : 0;
    }

    private Task WriteBlockAsync(string command, int at, byte[] data, int n, CancellationToken ct)
    {
        var head = Encoding.ASCII.GetBytes($"{command} {at:X} {n}\n");
        var all = new byte[head.Length + n];
        head.CopyTo(all, 0);
        Array.Copy(data, at, all, head.Length, n);
        ct.ThrowIfCancellationRequested();
        return WriteAsync(all, CancellationToken.None);   // a block is sent completely, the bridge would take what follows for the rest of it
    }

    private void Dispatch(string line)
    {
        _collector?.Invoke(line);
        lock (_lock)
        {
            for (int i = _waiters.Count - 1; i >= 0; i--)
                if (_waiters[i].match(line)) { _waiters[i].tcs.TrySetResult(line); _waiters.RemoveAt(i); }
        }
        LineReceived?.Invoke(line);
    }

    private Task<string> Expect(Func<string, bool> match, int timeoutMs, string what, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock) _waiters.Add((match, tcs));
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter((int)(timeoutMs * TimeoutScale));
        var reg = cts.Token.Register(() =>
        {
            lock (_lock) _waiters.RemoveAll(w => w.tcs == tcs);
            tcs.TrySetException(ct.IsCancellationRequested ? new OperationCanceledException(ct) : new TimeoutException($"Bridge antwortet nicht auf „{what}“."));
        });
        tcs.Task.ContinueWith(_ => { reg.Dispose(); cts.Dispose(); }, TaskScheduler.Default);
        return tcs.Task;
    }

    private async Task<string> CommandAsync(string cmd, Func<string, bool> match, int timeoutMs, CancellationToken ct)
    {
        var t = Expect(match, timeoutMs, cmd.Split(' ')[0], ct);
        await WriteAsync(cmd + "\n", ct).ConfigureAwait(false);
        return await t.ConfigureAwait(false);
    }

    private static void ThrowIfErr(string reply) { if (reply.StartsWith("# ERR")) throw new InvalidOperationException("Bridge: " + reply[2..]); }

    private async Task<T> Locked<T>(Func<Task<T>> f, CancellationToken ct)
    {
        await _cmd.WaitAsync(ct).ConfigureAwait(false);
        try { return await f().ConfigureAwait(false); }
        finally { _cmd.Release(); }
    }

    private Task Locked(Func<Task> f, CancellationToken ct) => Locked(async () => { await f(); return 0; }, ct);

    public Task<BridgeStatus> GetStatusAsync(CancellationToken ct = default) => Locked(async () =>
        BridgeStatus.Parse((await CommandAsync("INFO", l => l.StartsWith("# INFO "), 3000, ct))[7..]), ct);

    public Task ResetReceiveAsync(CancellationToken ct = default)
        => Locked(() => CommandAsync("RX", l => l.StartsWith("# OK rx"), 3000, ct), ct);

    public Task<byte[]> GetImageAsync(IProgress<double>? progress = null, CancellationToken ct = default) => Locked(async () =>
    {
        if (await BlockSizeAsync(ct) > 0)
        {
            _block = null;
            _blockProgress = progress;
            try
            {
                var r = await CommandAsync("GETB", l => l == "# IMG END" || l.StartsWith("# ERR"), 20000, ct);
                ThrowIfErr(r);
                return _block is { } b && _blockAt == b.Length ? b : throw new InvalidOperationException("Unvollständige Übertragung.");
            }
            finally { _block = null; _blockProgress = null; }
        }
        var img = new byte[Dc192Image.Size];
        int count = 0;
        try
        {
            _collector = l =>
            {
                if (!l.StartsWith("P ") || l.Length < 7 + 256) return;
                int a = Convert.ToInt32(l.Substring(2, 4), 16);
                var bytes = Convert.FromHexString(l.Substring(7, 256));
                Array.Copy(bytes, 0, img, a, 128);
                if (++count % 32 == 0) progress?.Report(count / 512.0);
            };
            await CommandAsync("GET", l => l == "# IMG END", 20000, ct);
        }
        finally { _collector = null; }
        if (count != 512) throw new InvalidOperationException($"Unvollständige Übertragung ({count}/512 Pakete).");
        return img;
    }, ct);

    /// <summary>Uploads the image in binary blocks or 128-byte PUT lines, several in flight to hide the round-trip time.</summary>
    public Task PutImageAsync(byte[] image, IProgress<double>? progress = null, CancellationToken ct = default) => Locked(async () =>
    {
        int block = await BlockSizeAsync(ct), step = block > 0 ? block : 128, window = block > 0 ? 4 : 8;
        var pending = new Queue<Task<string>>();
        for (int a = 0; a < Dc192Image.Size; a += step)
        {
            string addr = a.ToString("X4");
            pending.Enqueue(Expect(l => l == "# OK " + addr || l.StartsWith("# ERR"), 5000, "PUT", ct));
            if (block > 0) await WriteBlockAsync("PUTB", a, image, Math.Min(step, Dc192Image.Size - a), ct);
            else await WriteAsync($"PUT {addr} {Convert.ToHexString(image, a, 128)}\n", ct);
            if (pending.Count >= window) ThrowIfErr(await pending.Dequeue());
            if (a % 4096 == 0) progress?.Report(a / (double)Dc192Image.Size);
        }
        while (pending.Count > 0) ThrowIfErr(await pending.Dequeue());
        progress?.Report(1);
    }, ct);

    public Task StartSendAsync(int? gapMs = null, CancellationToken ct = default) => Locked(async () =>
        ThrowIfErr(await CommandAsync(gapMs is int g ? $"SEND {g}" : "SEND", l => l.StartsWith("# OK send") || l.StartsWith("# ERR"), 3000, ct)), ct);

    public Task AbortSendAsync(CancellationToken ct = default)
        => Locked(() => CommandAsync("ABORT", l => l.StartsWith("# OK abort"), 3000, ct), ct);

    public Task SendMidiAsync(byte[] bytes, CancellationToken ct = default)
        => Locked(() => CommandAsync("MIDI " + Convert.ToHexString(bytes), l => l.StartsWith("# OK midi"), 3000, ct), ct);

    public Task SetWifiAsync(string ssid, string password, CancellationToken ct = default)
        => Locked(() => CommandAsync($"WIFI {ssid}\t{password}", l => l.StartsWith("# OK wifi") || l.StartsWith("# WIFI "), 30000, ct), ct);

    public Task<JsonElement> GetConfigAsync(CancellationToken ct = default) => Locked(async () =>
    {
        var r = await CommandAsync("CFG", l => l.StartsWith("# CFG ") || l.StartsWith("# ERR"), 3000, ct);
        if (!r.StartsWith("# CFG ")) throw new InvalidOperationException("Die Firmware der Bridge ist zu alt für Einstellungen (Version 3 nötig).");
        using var doc = JsonDocument.Parse(r[6..]);
        return doc.RootElement.Clone();
    }, ct);

    public Task SetConfigAsync(IReadOnlyList<KeyValuePair<string, string>> values, CancellationToken ct = default) => Locked(async () =>
    {
        var errors = new List<string>();
        foreach (var (k, v) in values)
        {
            if (v.Contains('\n')) { errors.Add($"{k}: Zeilenumbruch nicht erlaubt"); continue; }
            var r = await CommandAsync($"SET {k} {v}", l => l.StartsWith("# OK set " + k) || l.StartsWith("# ERR"), 3000, ct);
            if (r.StartsWith("# ERR")) errors.Add(r.StartsWith("# ERR set ") ? r[10..] : r[2..]);
        }
        if (errors.Count > 0) throw new InvalidOperationException(string.Join("\n", errors));
    }, ct);

    public Task RestartAsync(CancellationToken ct = default)
        => Locked(() => CommandAsync("RESTART", l => l.StartsWith("# OK restart"), 3000, ct), ct);

    public Task<string> GetLogAsync(CancellationToken ct = default) => Locked(async () =>
    {
        var sb = new StringBuilder();
        try
        {
            _collector = l => { if (l.StartsWith("# L ")) sb.AppendLine(l[4..]); };
            var r = await CommandAsync("LOG", l => l == "# LOG END" || l.StartsWith("# ERR"), 5000, ct);
            if (r.StartsWith("# ERR")) throw new InvalidOperationException("Die Firmware der Bridge hat noch kein Protokoll (Version 3.2 nötig).");
        }
        finally { _collector = null; }
        return sb.ToString();
    }, ct);

    public Task<List<WifiNetwork>> ScanWifiAsync(CancellationToken ct = default) => Locked(async () =>
    {
        var r = await CommandAsync("WIFISCAN", l => l.StartsWith("# SCAN ") || l.StartsWith("# ERR"), 15000, ct);
        if (r.StartsWith("# ERR scan: ")) throw new InvalidOperationException(r[12..]);
        if (r.StartsWith("# ERR")) throw new InvalidOperationException("Die Firmware der Bridge kann noch keine Netze suchen (Version 3.2 nötig).");
        return WifiNetwork.ParseList(r[7..]);
    }, ct);

    /// <summary>Lines or blocks in flight during a firmware update (Bluetooth has a smaller receive buffer).</summary>
    protected virtual int OtaWindow => 8;

    private static void OtaCheck(string r)
    {
        if (r.StartsWith("# ERR ota: ")) throw new InvalidOperationException(r[11..]);
        ThrowIfErr(r);
    }

    public Task UpdateFirmwareAsync(byte[] fw, IProgress<double>? progress = null, CancellationToken ct = default) => Locked(async () =>
    {
        int block = await BlockSizeAsync(ct), chunk = block > 0 ? block : 512;
        var r = await CommandAsync($"OTA BEGIN {fw.Length}", l => l.StartsWith("# OK ota begin") || l.StartsWith("# ERR"), 15000, ct);
        if (r.StartsWith("# ERR") && !r.StartsWith("# ERR ota"))
            throw new InvalidOperationException("Die Firmware der Bridge kann sich noch nicht selbst aktualisieren (ab Version 3.3). Einmal unter „Bridge“ → „Neue Bridge per USB einrichten …“ installieren.");
        OtaCheck(r);
        var pending = new Queue<Task<string>>();
        try
        {
            for (int off = 0; off < fw.Length; off += chunk)
            {
                string a = off.ToString("X");
                pending.Enqueue(Expect(l => l == "# OK ota " + a || l.StartsWith("# ERR"), 10000, "OTA", ct));
                int n = Math.Min(chunk, fw.Length - off);
                if (block > 0) await WriteBlockAsync("OTAB", off, fw, n, ct);
                else await WriteAsync($"OTA W {a} {Convert.ToHexString(fw, off, n)}\n", ct);
                if (pending.Count >= OtaWindow) OtaCheck(await pending.Dequeue());
                if (off % 16384 == 0) progress?.Report(off / (double)fw.Length);
            }
            while (pending.Count > 0) OtaCheck(await pending.Dequeue());
        }
        catch
        {
            // Waits for the answer: the bridge first answers what was still on the way, and the next command must not take that for its own.
            try { await CommandAsync("OTA ABORT", l => l.StartsWith("# OK ota abort"), 3000, CancellationToken.None); } catch { }
            throw;
        }
        OtaCheck(await CommandAsync("OTA END", l => l.StartsWith("# OK ota end") || l.StartsWith("# ERR"), 20000, ct));
        progress?.Report(1);
    }, ct);

    public abstract void Dispose();
}

public sealed class SerialBridge : LineBridge
{
    private readonly SerialPort _port;
    public override string Description => $"USB ({_port.PortName})";

    public SerialBridge(string portName)
    {
        _port = new SerialPort(portName, 921600) { DtrEnable = false, RtsEnable = false, NewLine = "\n", Encoding = Encoding.UTF8 };
        _port.DataReceived += OnData;
        _port.Open();
    }

    public static string[] Ports() => SerialPort.GetPortNames().OrderBy(p => p.Length).ThenBy(p => p).ToArray();

    private void OnData(object sender, SerialDataReceivedEventArgs e)
    {
        string chunk;
        try { chunk = _port.ReadExisting(); } catch { return; }
        OnText(chunk);
    }

    protected override Task WriteAsync(string text, CancellationToken ct)
    {
        _port.Write(text);
        return Task.CompletedTask;
    }

    public override void Dispose()
    {
        try { _port.DataReceived -= OnData; _port.Close(); } catch { }
        _port.Dispose();
    }
}

public sealed class HttpBridge : IBridge
{
    private readonly HttpClient _http;
    public string Description => $"WLAN ({_http.BaseAddress?.Host})";

    public HttpBridge(string host)
    {
        if (!host.StartsWith("http")) host = "http://" + host;
        _http = new HttpClient { BaseAddress = new Uri(host.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(20) };
    }

    public async Task<BridgeStatus> GetStatusAsync(CancellationToken ct = default)
    {
        try { return BridgeStatus.Parse(await _http.GetStringAsync("api/status", ct)); }
        catch (HttpRequestException ex) { throw new InvalidOperationException(Explain(ex), ex); }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException($"Die Bridge unter {_http.BaseAddress?.Authority} antwortet nicht (Zeitüberschreitung). Ist sie im selben Netz wie dieser PC?", ex);
        }
    }

    /// <summary>Turns network errors into a hint what to check.</summary>
    private string Explain(HttpRequestException ex)
    {
        string host = _http.BaseAddress?.Host ?? "";
        var se = ex.InnerException as System.Net.Sockets.SocketException;
        return se?.SocketErrorCode switch
        {
            System.Net.Sockets.SocketError.HostNotFound or System.Net.Sockets.SocketError.NoData or System.Net.Sockets.SocketError.TryAgain =>
                host.EndsWith(".local")
                    ? $"„{host}“ wurde im Netz nicht gefunden. Ist die Bridge im selben WLAN wie dieser PC und mit dem Heimnetz verbunden (Status per Bluetooth prüfen)? Alternativ ihre IP-Adresse eintragen."
                    : $"„{host}“ wurde nicht gefunden – Adresse prüfen.",
            System.Net.Sockets.SocketError.ConnectionRefused => $"{host} lehnt die Verbindung ab – das ist vermutlich nicht die Bridge.",
            System.Net.Sockets.SocketError.TimedOut or System.Net.Sockets.SocketError.HostUnreachable or System.Net.Sockets.SocketError.NetworkUnreachable =>
                $"{host} ist nicht erreichbar. Ist die Bridge eingeschaltet und im selben Netz? Im eigenen Netz der Bridge lautet die Adresse 192.168.4.1.",
            _ => $"WLAN-Verbindung zur Bridge fehlgeschlagen: {ex.Message}",
        };
    }

    public async Task<string> GetLogAsync(CancellationToken ct = default)
    {
        var r = await _http.GetAsync("api/log", ct);
        if (!r.IsSuccessStatusCode) throw new InvalidOperationException("Die Firmware der Bridge hat noch kein Protokoll (Version 3.2 nötig).");
        return await r.Content.ReadAsStringAsync(ct);
    }

    public async Task<List<WifiNetwork>> ScanWifiAsync(CancellationToken ct = default)
    {
        var r = await _http.GetAsync("api/scan", ct);
        var body = await r.Content.ReadAsStringAsync(ct);
        if (r.StatusCode == System.Net.HttpStatusCode.NotFound) throw new InvalidOperationException("Die Firmware der Bridge kann noch keine Netze suchen (Version 3.2 nötig).");
        if (!r.IsSuccessStatusCode) throw new InvalidOperationException(body);
        return WifiNetwork.ParseList(body);
    }

    private async Task PostAsync(string path, HttpContent? content, CancellationToken ct)
    {
        var r = await _http.PostAsync(path, content ?? new StringContent(""), ct);
        if (!r.IsSuccessStatusCode) throw new InvalidOperationException("Bridge: " + await r.Content.ReadAsStringAsync(ct));
    }

    public Task ResetReceiveAsync(CancellationToken ct = default) => PostAsync("api/receive", null, ct);

    public async Task<byte[]> GetImageAsync(IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var b = await _http.GetByteArrayAsync("api/image", ct);
        progress?.Report(1);
        if (b.Length != Dc192Image.Size) throw new InvalidOperationException($"Falsche Abbildgröße {b.Length}");
        return b;
    }

    public async Task PutImageAsync(byte[] image, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var c = new ByteArrayContent(image);
        c.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        var r = await _http.PutAsync("api/image", c, ct);
        if (!r.IsSuccessStatusCode) throw new InvalidOperationException("Bridge: " + await r.Content.ReadAsStringAsync(ct));
        progress?.Report(1);
    }

    public Task StartSendAsync(int? gapMs = null, CancellationToken ct = default) => PostAsync(gapMs is int g ? $"api/send?gap={g}" : "api/send", null, ct);
    public Task AbortSendAsync(CancellationToken ct = default) => PostAsync("api/abort", null, ct);
    public Task SendMidiAsync(byte[] bytes, CancellationToken ct = default)
        => _live is { Available: true } l && bytes.Length <= 64
            ? l.SendAsync(bytes, ct)
            : PostAsync("api/midi", new StringContent(Convert.ToHexString(bytes)), ct);

    private LiveLink? _live;
    private bool _disposed;

    public async Task<bool> KeepLiveAsync(CancellationToken ct = default)
    {
        if (_live == null)
        {
            var l = await LiveLink.OpenAsync(_http.BaseAddress!.Host, ct: ct);
            if (_disposed) { l.Dispose(); return false; }
            _live = l;
        }
        return await _live.KeepAliveAsync(ct) && _live.LowLatency;
    }

    public async Task SetWifiAsync(string ssid, string password, CancellationToken ct = default)
    {
        try { await PostAsync("api/wifi", new FormUrlEncodedContent(new Dictionary<string, string> { ["ssid"] = ssid, ["pass"] = password }), ct); }
        catch (HttpRequestException) { /* bridge restarts */ }
    }

    public async Task<JsonElement> GetConfigAsync(CancellationToken ct = default)
    {
        var r = await _http.GetAsync("api/config", ct);
        if (!r.IsSuccessStatusCode) throw new InvalidOperationException("Die Firmware der Bridge ist zu alt für Einstellungen (Version 3 nötig).");
        using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct));
        return doc.RootElement.Clone();
    }

    public async Task SetConfigAsync(IReadOnlyList<KeyValuePair<string, string>> values, CancellationToken ct = default)
    {
        var r = await _http.PostAsync("api/config", new FormUrlEncodedContent(values), ct);
        var body = await r.Content.ReadAsStringAsync(ct);
        if (!r.IsSuccessStatusCode) throw new InvalidOperationException("Bridge: " + body);
        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.GetProperty("ok").GetBoolean())
            throw new InvalidOperationException(string.Join("\n", doc.RootElement.GetProperty("errors").EnumerateArray().Select(e => e.GetString())));
    }

    public Task RestartAsync(CancellationToken ct = default) => PostAsync("api/restart", null, ct);

    public async Task UpdateFirmwareAsync(byte[] fw, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        using var http = new HttpClient { BaseAddress = _http.BaseAddress, Timeout = TimeSpan.FromMinutes(4) };
        HttpResponseMessage r;
        try { r = await http.PostAsync("api/update", new ProgressContent(fw, progress), ct); }
        catch (HttpRequestException ex) { throw new InvalidOperationException(Explain(ex), ex); }
        var body = await r.Content.ReadAsStringAsync(ct);
        if (r.StatusCode == System.Net.HttpStatusCode.NotFound)
            throw new InvalidOperationException("Die Firmware der Bridge kann sich noch nicht selbst aktualisieren (ab Version 3.3). Einmal unter „Bridge“ → „Neue Bridge per USB einrichten …“ installieren.");
        if (!r.IsSuccessStatusCode) throw new InvalidOperationException(body);
        progress?.Report(1);
    }

    /// <summary>Request body that reports how much has been sent.</summary>
    private sealed class ProgressContent : HttpContent
    {
        private readonly byte[] _data;
        private readonly IProgress<double>? _progress;

        public ProgressContent(byte[] data, IProgress<double>? progress)
        {
            _data = data;
            _progress = progress;
            Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        }

        protected override async Task SerializeToStreamAsync(System.IO.Stream stream, System.Net.TransportContext? context)
        {
            for (int o = 0; o < _data.Length; o += 8192)
            {
                await stream.WriteAsync(_data.AsMemory(o, Math.Min(8192, _data.Length - o)));
                _progress?.Report(0.98 * (o + 8192) / _data.Length);
            }
        }

        protected override bool TryComputeLength(out long length) { length = _data.Length; return true; }
    }

    public void Dispose() { _disposed = true; _live?.Dispose(); _http.Dispose(); }
}

/// <summary>High-level procedures: read the console memory, write it back.</summary>
public static class Transfer
{
    /// <summary>Waits until the console has dumped its memory (user presses SCENE 7+8 in "rEAd" mode).</summary>
    public static async Task<byte[]> ReceiveFromConsoleAsync(IBridge b, IProgress<(string text, double frac)> progress, CancellationToken ct)
    {
        int lastPackets = -1;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var st = await b.GetStatusAsync(ct);
            if (st.RxComplete)
            {
                progress.Report(("Übertrage Abbild zur App …", 1));
                return await b.GetImageAsync(null, ct);
            }
            if (st.RxPackets != lastPackets)
            {
                lastPackets = st.RxPackets;
                progress.Report((st.RxPackets == 0 ? "Warte auf Daten vom Pult …" : $"Empfange … {st.RxPackets}/512 Pakete", st.RxPackets / 512.0));
            }
            await Task.Delay(400, ct);
        }
    }

    public static async Task SendToConsoleAsync(IBridge b, byte[] image, IProgress<(string text, double frac)> progress, CancellationToken ct)
    {
        progress.Report(("Lade Abbild in die Bridge …", 0));
        await b.PutImageAsync(image, null, ct);
        await b.StartSendAsync(null, ct);
        try
        {
            while (true)
            {
                await Task.Delay(500, ct);
                var st = await b.GetStatusAsync(ct);
                progress.Report(($"Sende an Pult … {st.TxPos}/{st.TxTotal}", st.TxTotal == 0 ? 0 : st.TxPos / (double)st.TxTotal));
                if (st.TxState == 2) return;
                if (st.TxState == 3) throw new OperationCanceledException("Senden abgebrochen");
            }
        }
        catch (OperationCanceledException)
        {
            try { await b.AbortSendAsync(); } catch { }
            throw;
        }
    }
}
