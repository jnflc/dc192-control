using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Windows.Devices.Enumeration;
using Windows.Devices.Midi;

namespace Dc192Control.Core;

/// <summary>MIDI note map of the DC-192 (manual, "MIDI operation"): received on the MIDI IN socket in DMX mode.</summary>
public static class Dc192Midi
{
    public const int Blackout = 52, Auto = 51, Audio = 50;
    public static int Chase(int i) => i;          // 0..11
    public static int Scene(int i) => 12 + i;     // 0..7
    public static int Bank(int i) => 20 + i;      // 0..29

    public static string Describe(int note) => note switch
    {
        < 12 => $"Chase {note + 1}",
        < 20 => $"Szene {note - 11}",
        < 50 => $"Bank {note - 19}",
        50 => "Audio",
        51 => "Auto",
        52 => "Blackout",
        _ => $"Note {note}"
    };

    public static byte[] NoteOn(int channel, int note, int velocity = 127) => new[] { (byte)(0x90 | (channel & 15)), (byte)note, (byte)velocity };
    public static byte[] NoteOff(int channel, int note) => new[] { (byte)(0x80 | (channel & 15)), (byte)note, (byte)0 };
}

public sealed class MidiPortInfo
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public override string ToString() => Name;
}

/// <summary>Windows MIDI (WinRT). USB MIDI of the DC-192 appears as "USB MIDI" (CH345).</summary>
public sealed class WinMidi : IDisposable
{
    private IMidiOutPort? _out;
    private MidiInPort? _in;
    public event Action<byte[]>? MessageReceived;

    public static async Task<List<MidiPortInfo>> OutputsAsync()
        => (await DeviceInformation.FindAllAsync(MidiOutPort.GetDeviceSelector())).Select(d => new MidiPortInfo { Id = d.Id, Name = d.Name }).ToList();

    public static async Task<List<MidiPortInfo>> InputsAsync()
        => (await DeviceInformation.FindAllAsync(MidiInPort.GetDeviceSelector())).Select(d => new MidiPortInfo { Id = d.Id, Name = d.Name }).ToList();

    public async Task OpenOutAsync(string id)
    {
        _out?.Dispose();
        _out = await MidiOutPort.FromIdAsync(id) ?? throw new InvalidOperationException("MIDI-Ausgang konnte nicht geöffnet werden.");
    }

    public async Task OpenInAsync(string id)
    {
        if (_in != null) { _in.MessageReceived -= OnIn; _in.Dispose(); }
        _in = await MidiInPort.FromIdAsync(id) ?? throw new InvalidOperationException("MIDI-Eingang konnte nicht geöffnet werden.");
        _in.MessageReceived += OnIn;
    }

    private void OnIn(MidiInPort sender, MidiMessageReceivedEventArgs args)
    {
        var raw = args.Message.RawData.ToArray();
        MessageReceived?.Invoke(raw);
    }

    public bool HasOutput => _out != null;

    public void Send(byte[] msg)
    {
        if (_out == null) throw new InvalidOperationException("Kein MIDI-Ausgang gewählt.");
        _out.SendBuffer(msg.AsBuffer());
    }

    public void Dispose()
    {
        _out?.Dispose();
        if (_in != null) { _in.MessageReceived -= OnIn; _in.Dispose(); }
    }
}

internal static class BufferExt
{
    public static Windows.Storage.Streams.IBuffer AsBuffer(this byte[] b)
        => System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(b);

    public static byte[] ToArray(this Windows.Storage.Streams.IBuffer b)
        => System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray(b);
}
