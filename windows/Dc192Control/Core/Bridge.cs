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
    int TxState, int TxPos, int TxTotal, string Wifi, string Ip, string Ssid)
{
    public static BridgeStatus Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        string S(string k) => r.TryGetProperty(k, out var v) ? v.ToString() : "";
        int I(string k) => r.TryGetProperty(k, out var v) && v.TryGetInt32(out var x) ? x : 0;
        bool B(string k) => r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.True;
        return new BridgeStatus(S("fw"), B("image_valid"), I("rx_packets"), B("rx_complete"), I("rx_idle_ms"),
            I("tx_state"), I("tx_pos"), I("tx_total"), S("wifi"), S("ip"), S("ssid"));
    }
}

/// <summary>Connection to the ESP32-S3 bridge (USB serial or WLAN/HTTP).</summary>
public interface IBridge : IDisposable
{
    string Description { get; }
    Task<BridgeStatus> GetStatusAsync(CancellationToken ct = default);
    Task ResetReceiveAsync(CancellationToken ct = default);
    Task<byte[]> GetImageAsync(IProgress<double>? progress = null, CancellationToken ct = default);
    Task PutImageAsync(byte[] image, IProgress<double>? progress = null, CancellationToken ct = default);
    Task StartSendAsync(int gapMs = 50, CancellationToken ct = default);
    Task AbortSendAsync(CancellationToken ct = default);
    Task SendMidiAsync(byte[] bytes, CancellationToken ct = default);
    Task SetWifiAsync(string ssid, string password, CancellationToken ct = default);
}

public sealed class SerialBridge : IBridge
{
    private readonly SerialPort _port;
    private readonly StringBuilder _rx = new();
    private readonly object _lock = new();
    private readonly List<(Func<string, bool> match, TaskCompletionSource<string> tcs)> _waiters = new();
    private readonly SemaphoreSlim _cmd = new(1, 1);
    private Action<string>? _collector;

    public event Action<string>? LineReceived;
    public string Description => $"USB ({_port.PortName})";

    public SerialBridge(string portName)
    {
        _port = new SerialPort(portName, 921600) { DtrEnable = false, RtsEnable = false, NewLine = "\n", Encoding = Encoding.ASCII };
        _port.DataReceived += OnData;
        _port.Open();
    }

    public static string[] Ports() => SerialPort.GetPortNames().OrderBy(p => p.Length).ThenBy(p => p).ToArray();

    private void OnData(object sender, SerialDataReceivedEventArgs e)
    {
        string chunk;
        try { chunk = _port.ReadExisting(); } catch { return; }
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

    private async Task<string> CommandAsync(string cmd, Func<string, bool> match, int timeoutMs, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock) _waiters.Add((match, tcs));
        _port.Write(cmd + "\n");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        await using (cts.Token.Register(() => tcs.TrySetException(new TimeoutException($"Bridge antwortet nicht auf „{cmd.Split(' ')[0]}“."))))
            return await tcs.Task.ConfigureAwait(false);
    }

    private static void ThrowIfErr(string reply) { if (reply.StartsWith("# ERR")) throw new InvalidOperationException("Bridge: " + reply[2..]); }

    public async Task<BridgeStatus> GetStatusAsync(CancellationToken ct = default)
    {
        await _cmd.WaitAsync(ct);
        try
        {
            var r = await CommandAsync("INFO", l => l.StartsWith("# INFO "), 3000, ct);
            return BridgeStatus.Parse(r[7..]);
        }
        finally { _cmd.Release(); }
    }

    public async Task ResetReceiveAsync(CancellationToken ct = default)
    {
        await _cmd.WaitAsync(ct);
        try { await CommandAsync("RX", l => l.StartsWith("# OK rx"), 3000, ct); }
        finally { _cmd.Release(); }
    }

    public async Task<byte[]> GetImageAsync(IProgress<double>? progress = null, CancellationToken ct = default)
    {
        await _cmd.WaitAsync(ct);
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
        finally { _collector = null; _cmd.Release(); }
        if (count != 512) throw new InvalidOperationException($"Unvollständige Übertragung ({count}/512 Pakete).");
        return img;
    }

    public async Task PutImageAsync(byte[] image, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        await _cmd.WaitAsync(ct);
        try
        {
            for (int a = 0; a < Dc192Image.Size; a += 128)
            {
                string addr = a.ToString("X4");
                var r = await CommandAsync($"PUT {addr} {Convert.ToHexString(image, a, 128)}",
                    l => l == "# OK " + addr || l.StartsWith("# ERR"), 3000, ct);
                ThrowIfErr(r);
                if (a % 4096 == 0) progress?.Report(a / (double)Dc192Image.Size);
            }
            progress?.Report(1);
        }
        finally { _cmd.Release(); }
    }

    public async Task StartSendAsync(int gapMs = 50, CancellationToken ct = default)
    {
        await _cmd.WaitAsync(ct);
        try { ThrowIfErr(await CommandAsync($"SEND {gapMs}", l => l.StartsWith("# OK send") || l.StartsWith("# ERR"), 3000, ct)); }
        finally { _cmd.Release(); }
    }

    public async Task AbortSendAsync(CancellationToken ct = default)
    {
        await _cmd.WaitAsync(ct);
        try { await CommandAsync("ABORT", l => l.StartsWith("# OK abort"), 3000, ct); }
        finally { _cmd.Release(); }
    }

    public async Task SendMidiAsync(byte[] bytes, CancellationToken ct = default)
    {
        await _cmd.WaitAsync(ct);
        try { await CommandAsync("MIDI " + Convert.ToHexString(bytes), l => l.StartsWith("# OK midi"), 3000, ct); }
        finally { _cmd.Release(); }
    }

    public async Task SetWifiAsync(string ssid, string password, CancellationToken ct = default)
    {
        await _cmd.WaitAsync(ct);
        try { await CommandAsync($"WIFI {ssid}\t{password}", l => l.StartsWith("# WIFI "), 30000, ct); }
        finally { _cmd.Release(); }
    }

    public void Dispose()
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
        => BridgeStatus.Parse(await _http.GetStringAsync("api/status", ct));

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

    public Task StartSendAsync(int gapMs = 50, CancellationToken ct = default) => PostAsync($"api/send?gap={gapMs}", null, ct);
    public Task AbortSendAsync(CancellationToken ct = default) => PostAsync("api/abort", null, ct);
    public Task SendMidiAsync(byte[] bytes, CancellationToken ct = default)
        => PostAsync("api/midi", new StringContent(Convert.ToHexString(bytes)), ct);

    public async Task SetWifiAsync(string ssid, string password, CancellationToken ct = default)
    {
        try { await PostAsync("api/wifi", new FormUrlEncodedContent(new Dictionary<string, string> { ["ssid"] = ssid, ["pass"] = password }), ct); }
        catch (HttpRequestException) { /* bridge restarts */ }
    }

    public void Dispose() => _http.Dispose();
}

/// <summary>High-level procedures: read the console memory, write it back.</summary>
public static class Transfer
{
    /// <summary>Waits until the console has dumped its memory (user holds SCENE 7+8 in "rEAd" mode).</summary>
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
        await b.StartSendAsync(50, ct);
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
