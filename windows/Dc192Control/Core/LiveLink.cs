using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Dc192Control.Core;

/// <summary>
/// Low-latency MIDI to the bridge over UDP (firmware 3.4+, see firmware/src/live.h). Every datagram is repeated until
/// the bridge acknowledges it; the bridge plays repeated ones only once. While packets arrive the bridge pauses
/// Bluetooth and WLAN power saving, which otherwise delays each packet by up to some 100 ms.
/// </summary>
public sealed class LiveLink : IDisposable
{
    public const int DefaultPort = 1920;
    private readonly UdpClient _udp;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<ushort, TaskCompletionSource<bool>> _open = new();
    private int _seq = Random.Shared.Next(0x10000);

    /// <summary>The bridge has answered at least once, so its firmware supports live mode.</summary>
    public bool Available { get; private set; }
    /// <summary>Bluetooth and power saving are paused in the bridge.</summary>
    public bool LowLatency { get; private set; }

    private LiveLink(UdpClient udp) { _udp = udp; _ = ReceiveAsync(); }

    public static async Task<LiveLink> OpenAsync(string host, int port = DefaultPort, CancellationToken ct = default)
    {
        var ip = IPAddress.TryParse(host, out var a) ? a
            : (await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, ct)).FirstOrDefault()
              ?? throw new InvalidOperationException($"„{host}“ wurde nicht gefunden.");
        var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.Connect(ip, port);
        return new LiveLink(udp);
    }

    private async Task ReceiveAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var d = (await _udp.ReceiveAsync(_stop.Token)).Buffer;
                if (d.Length != 6 || d[0] != 'D' || d[1] != 'L' || d[2] != 'A') continue;
                Available = true;
                LowLatency = d[5] != 0;
                if (_open.TryRemove((ushort)(d[3] | d[4] << 8), out var t)) t.TrySetResult(true);
            }
            catch (SocketException) { await Task.Delay(20); }   // port closed: firmware without live mode
            catch { return; }
        }
    }

    private async Task<bool> ExchangeAsync(char type, byte[] data, int timeoutMs, CancellationToken ct)
    {
        ushort seq = (ushort)Interlocked.Increment(ref _seq);
        var p = new byte[5 + data.Length];
        p[0] = (byte)'D'; p[1] = (byte)'L'; p[2] = (byte)type; p[3] = (byte)seq; p[4] = (byte)(seq >> 8);
        data.CopyTo(p, 5);
        var t = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _open[seq] = t;
        try
        {
            var sw = Stopwatch.StartNew();
            for (int wait = 15; sw.ElapsedMilliseconds < timeoutMs; wait = Math.Min(wait * 2, 120))
            {
                try { _udp.Send(p); } catch (SocketException) { }
                if (await Task.WhenAny(t.Task, Task.Delay(wait, ct)).ConfigureAwait(false) == t.Task) return true;
                ct.ThrowIfCancellationRequested();
            }
            return false;
        }
        finally { _open.TryRemove(seq, out _); }
    }

    public Task<bool> KeepAliveAsync(CancellationToken ct = default) => ExchangeAsync('K', Array.Empty<byte>(), 1500, ct);

    public async Task SendAsync(byte[] midi, CancellationToken ct = default)
    {
        if (!await ExchangeAsync('M', midi, 1500, ct)) throw new InvalidOperationException("Die Bridge hat den MIDI-Befehl nicht bestätigt.");
    }

    public void Dispose() { _stop.Cancel(); _udp.Dispose(); }
}
