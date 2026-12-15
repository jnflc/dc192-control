using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Storage.Streams;

namespace Dc192Control.Core;

public sealed record BleDeviceInfo(ulong Address, string Name, short Rssi)
{
    public string AddressText => string.Join(":", BitConverter.GetBytes(Address).Take(6).Reverse().Select(b => b.ToString("X2")));
    public override string ToString() => $"{Name}  ({AddressText}, {Rssi} dBm)";
}

/// <summary>Bridge over Bluetooth LE: the same line protocol as USB, carried by two GATT characteristics.</summary>
public sealed class BleBridge : LineBridge, IBridge   // IBridge again: KeepLiveAsync/EndLiveAsync replace its defaults
{
    public static readonly Guid ServiceUuid = Guid.Parse("0d1c0001-8b8e-4f6a-9c2b-3f1d2c192000");
    private static readonly Guid RxUuid = Guid.Parse("0d1c0002-8b8e-4f6a-9c2b-3f1d2c192000");
    private static readonly Guid TxUuid = Guid.Parse("0d1c0003-8b8e-4f6a-9c2b-3f1d2c192000");

    private readonly BluetoothLEDevice _dev;
    private readonly GattSession _session;
    private readonly GattCharacteristic _rx, _tx;
    private readonly bool _writeNoResponse;
    private readonly Decoder _utf8 = Encoding.UTF8.GetDecoder();
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly string _name;
    private bool _disposed;

    public override string Description => $"Bluetooth ({_name})";
    protected override double TimeoutScale => 3;
    protected override int OtaWindow => 4;
    public bool IsConnected => _dev.ConnectionStatus == BluetoothConnectionStatus.Connected;
    public event Action? Disconnected;

    private BleBridge(BluetoothLEDevice dev, GattSession session, GattCharacteristic rx, GattCharacteristic tx, string name)
    {
        _dev = dev; _session = session; _rx = rx; _tx = tx; _name = name;
        _writeNoResponse = rx.CharacteristicProperties.HasFlag(GattCharacteristicProperties.WriteWithoutResponse);
        _tx.ValueChanged += OnNotify;
        _dev.ConnectionStatusChanged += (d, _) => { if (d.ConnectionStatus == BluetoothConnectionStatus.Disconnected && !_disposed) Disconnected?.Invoke(); };
    }

    /// <summary>Firmware 3.1+: manufacturer data FFFF "DC"; 3.0: command service UUID in the advertisement.</summary>
    private static bool IsBridge(BluetoothLEAdvertisement ad)
    {
        if (ad.ServiceUuids.Contains(ServiceUuid)) return true;
        foreach (var m in ad.ManufacturerData)
        {
            if (m.CompanyId != 0xFFFF || m.Data.Length != 2) continue;
            var d = m.Data.ToArray();
            if (d[0] == (byte)'D' && d[1] == (byte)'C') return true;
        }
        return false;
    }

    /// <summary>Scans for bridges (devices advertising the command service).</summary>
    public static async Task<List<BleDeviceInfo>> ScanAsync(TimeSpan duration, CancellationToken ct = default)
    {
        var found = new Dictionary<ulong, BleDeviceInfo>();
        var names = new Dictionary<ulong, string>();
        var w = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Active };
        w.Received += (_, a) =>
        {
            lock (found)
            {
                if (!string.IsNullOrEmpty(a.Advertisement.LocalName)) names[a.BluetoothAddress] = a.Advertisement.LocalName;
                bool ours = IsBridge(a.Advertisement) || found.ContainsKey(a.BluetoothAddress);
                if (!ours) return;
                names.TryGetValue(a.BluetoothAddress, out var n);
                found[a.BluetoothAddress] = new BleDeviceInfo(a.BluetoothAddress, n ?? "DC192-Bridge", a.RawSignalStrengthInDBm);
            }
        };
        var stopped = new TaskCompletionSource<BluetoothError>(TaskCreationOptions.RunContinuationsAsynchronously);
        w.Stopped += (_, e) => stopped.TrySetResult(e.Error);
        w.Start();
        try
        {
            var done = await Task.WhenAny(Task.Delay(duration, ct), stopped.Task);
            if (done == stopped.Task && stopped.Task.Result != BluetoothError.Success)
                throw new InvalidOperationException(stopped.Task.Result switch
                {
                    BluetoothError.RadioNotAvailable => "Bluetooth ist an diesem PC nicht vorhanden oder ausgeschaltet (Windows-Einstellungen → Bluetooth und Geräte).",
                    BluetoothError.DisabledByPolicy or BluetoothError.DisabledByUser => "Bluetooth ist an diesem PC gesperrt oder ausgeschaltet.",
                    BluetoothError.ConsentRequired => "Windows erlaubt der App den Bluetooth-Zugriff nicht (Datenschutz-Einstellungen).",
                    var e => $"Bluetooth-Suche fehlgeschlagen ({e}).",
                });
            ct.ThrowIfCancellationRequested();
        }
        finally { w.Stop(); }
        lock (found)
            return found.Values.Select(d => names.TryGetValue(d.Address, out var n) ? d with { Name = n } : d)
                .OrderByDescending(d => d.Rssi).ToList();
    }

    public static async Task<BleBridge> ConnectAsync(ulong address, CancellationToken ct = default)
    {
        var dev = await BluetoothLEDevice.FromBluetoothAddressAsync(address).AsTask(ct)
            ?? throw new InvalidOperationException("Bluetooth-Gerät nicht gefunden. Ist Bluetooth am PC eingeschaltet?");
        try
        {
            var session = await GattSession.FromDeviceIdAsync(dev.BluetoothDeviceId).AsTask(ct);
            session.MaintainConnection = true;
            GattDeviceServicesResult sr = null!;
            for (int i = 0; i < 3; i++)
            {
                sr = await dev.GetGattServicesForUuidAsync(ServiceUuid, BluetoothCacheMode.Uncached).AsTask(ct);
                if (sr.Status == GattCommunicationStatus.Success && sr.Services.Count > 0) break;
                await Task.Delay(500, ct);
            }
            if (sr.Status != GattCommunicationStatus.Success || sr.Services.Count == 0)
                throw new InvalidOperationException("Bridge per Bluetooth nicht erreichbar (Dienst nicht gefunden). Steckt sie und ist Bluetooth in der Bridge an?");
            var svc = sr.Services[0];
            var cr = await svc.GetCharacteristicsAsync(BluetoothCacheMode.Uncached).AsTask(ct);
            var rx = cr.Characteristics.FirstOrDefault(c => c.Uuid == RxUuid);
            var tx = cr.Characteristics.FirstOrDefault(c => c.Uuid == TxUuid);
            if (rx == null || tx == null) throw new InvalidOperationException("Unerwarteter Bluetooth-Dienst (alte Firmware?).");
            var st = await tx.WriteClientCharacteristicConfigurationDescriptorAsync(GattClientCharacteristicConfigurationDescriptorValue.Notify).AsTask(ct);
            if (st != GattCommunicationStatus.Success) throw new InvalidOperationException("Benachrichtigungen der Bridge ließen sich nicht einschalten.");
            var name = string.IsNullOrEmpty(dev.Name) ? "DC192-Bridge" : dev.Name;
            return new BleBridge(dev, session, rx, tx, name);
        }
        catch
        {
            dev.Dispose();
            throw;
        }
    }

    private void OnNotify(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        var bytes = args.CharacteristicValue.ToArray();
        var chars = new char[_utf8.GetCharCount(bytes, 0, bytes.Length)];
        lock (_utf8) _utf8.GetChars(bytes, 0, bytes.Length, chars, 0);
        OnText(new string(chars));
    }

    protected override async Task WriteAsync(string text, CancellationToken ct)
    {
        var data = Encoding.UTF8.GetBytes(text);
        await _write.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            int chunk = Math.Max(20, Math.Min(_session.MaxPduSize - 3, 512));
            for (int o = 0; o < data.Length; o += chunk)
            {
                var part = data.AsBuffer(o, Math.Min(chunk, data.Length - o));
                var opt = _writeNoResponse ? GattWriteOption.WriteWithoutResponse : GattWriteOption.WriteWithResponse;
                var r = await _rx.WriteValueWithResultAsync(part, opt).AsTask(ct).ConfigureAwait(false);
                if (r.Status != GattCommunicationStatus.Success)
                    throw new InvalidOperationException(r.Status == GattCommunicationStatus.Unreachable
                        ? "Bluetooth-Verbindung zur Bridge verloren." : $"Bluetooth-Schreibfehler ({r.Status}).");
            }
        }
        finally { _write.Release(); }
    }

    private int _rttMs;

    /// <summary>Live mode over Bluetooth (firmware 3.5+, see firmware/src/live.h): short interval, WLAN of the bridge paused.</summary>
    public async Task<LiveInfo> KeepLiveAsync(CancellationToken ct = default)
    {
        var (reply, ms) = await Locked(async () =>
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var r = await CommandAsync($"LIVE 6 {_rttMs}", l => l.StartsWith("# OK live") || l.StartsWith("# ERR unknown"), 2000, ct);
            return (r, (int)Math.Ceiling(sw.Elapsed.TotalMilliseconds));
        }, ct);
        var p = reply.Split(' ');
        if (p.Length < 5 || !int.TryParse(p[3], out int state) || !int.TryParse(p[4], out int us))
            return new LiveInfo(false, "Bluetooth ohne Live-Modus (braucht Bridge-Firmware 3.5).", 5000);
        _rttMs = ms;
        string t = $"Takt {us / 1000.0:0.##} ms, Antwort nach {ms} ms";
        return state switch
        {
            1 => new LiveInfo(true, $"Live-Modus über Bluetooth aktiv: {t}. WLAN der Bridge pausiert.", 1000),
            2 => new LiveInfo(true, $"Live-Modus über Bluetooth: {t}. WLAN bleibt an, solange es eine andere App benutzt.", 1000),
            _ => new LiveInfo(false, "Live-Modus nicht aktiv.", 1000),
        };
    }

    public Task EndLiveAsync()
        => Locked(() => CommandAsync("LIVE 0", l => l.StartsWith("# OK live") || l.StartsWith("# ERR unknown"), 1000, default), default);

    public override void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _tx.ValueChanged -= OnNotify; } catch { }
        try { _rx.Service.Dispose(); } catch { }
        try { _session.Dispose(); } catch { }
        try { _dev.Dispose(); } catch { }
    }
}
