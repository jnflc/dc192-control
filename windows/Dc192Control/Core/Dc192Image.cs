using System;
using System.Collections.Generic;

namespace Dc192Control.Core;

/// <summary>
/// 64 KiB memory image of the Botex DC-192 (as read/written over the front RS-485 port).
/// Layout (see docs/PROTOCOL.md):
///   0x0100        header "AA 55 AA 55 00 00 00 01"
///   0x0200+n*256  chase n (0..11): N, N step bytes (scene<<5|bank), ~N, "99 66"
///   0x0E00+s*256  scene s = bank*8 + scene (0..239):
///                 +0x00 "99 66", +0x02..0xC1 192 channel values (fixture-major: fixture*16 + channel),
///                 +0xC2 "99 66", rest 0x00
/// </summary>
public sealed class Dc192Image
{
    public const int Size = 65536;
    public const int Banks = 30;
    public const int ScenesPerBank = 8;
    public const int SceneCount = Banks * ScenesPerBank;
    public const int Fixtures = 12;
    public const int ChannelsPerFixture = 16;
    public const int Channels = Fixtures * ChannelsPerFixture;
    public const int Chases = 12;
    public const int SceneBase = 0x0E00;
    public const int ChaseBase = 0x0200;
    public const int BlockSize = 0x100;

    public byte[] Data { get; }

    public event EventHandler? Changed;

    public Dc192Image() : this(CreateBlank()) { }

    public Dc192Image(byte[] data)
    {
        if (data.Length != Size) throw new ArgumentException($"Ein DC-192-Abbild hat genau {Size} Byte (Datei: {data.Length} Byte).");
        Data = (byte[])data.Clone();
    }

    public static byte[] CreateBlank()
    {
        var d = new byte[Size];
        Array.Fill(d, (byte)0xFF);
        byte[] hdr = { 0xAA, 0x55, 0xAA, 0x55, 0x00, 0x00, 0x00, 0x01 };
        Array.Copy(hdr, 0, d, 0x100, hdr.Length);
        for (int c = 0; c < Chases; c++) d[ChaseBase + c * BlockSize] = 0;
        return d;
    }

    public bool LooksValid => Data[0x100] == 0xAA && Data[0x101] == 0x55 && Data[0x102] == 0xAA && Data[0x103] == 0x55;

    public static int SceneIndex(int bank, int scene) => bank * ScenesPerBank + scene;
    public static int SceneOffset(int index) => SceneBase + index * BlockSize;

    public bool IsRecorded(int index)
    {
        int o = SceneOffset(index);
        return Data[o] == 0x99 && Data[o + 1] == 0x66 && Data[o + 0xC2] == 0x99 && Data[o + 0xC3] == 0x66;
    }

    public byte GetChannel(int index, int channel)
    {
        if (!IsRecorded(index)) return 0;
        return Data[SceneOffset(index) + 2 + channel];
    }

    public byte GetChannel(int index, int fixture, int channel) => GetChannel(index, fixture * ChannelsPerFixture + channel);

    public byte[] GetScene(int index)
    {
        var v = new byte[Channels];
        if (IsRecorded(index)) Array.Copy(Data, SceneOffset(index) + 2, v, 0, Channels);
        return v;
    }

    public void SetChannel(int index, int channel, byte value)
    {
        EnsureRecorded(index);
        Data[SceneOffset(index) + 2 + channel] = value;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetScene(int index, byte[] values)
    {
        if (values.Length != Channels) throw new ArgumentException("192 Kanalwerte erwartet");
        EnsureRecorded(index);
        Array.Copy(values, 0, Data, SceneOffset(index) + 2, Channels);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Writes an all-zero scene with valid markers.</summary>
    public void ClearScene(int index)
    {
        int o = SceneOffset(index);
        Array.Clear(Data, o, BlockSize);
        WriteMarkers(o);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void EnsureRecorded(int index)
    {
        if (IsRecorded(index)) return;
        int o = SceneOffset(index);
        Array.Clear(Data, o, BlockSize);
        WriteMarkers(o);
    }

    private void WriteMarkers(int o)
    {
        Data[o] = 0x99; Data[o + 1] = 0x66;
        Data[o + 0xC2] = 0x99; Data[o + 0xC3] = 0x66;
    }

    // ---- chases ----
    // Block: N, N step bytes, ~N, "99 66"; rest of the block is stale data. Empty chase: N = 0.
    // Step byte = scene << 5 | bank (scene 0..7, bank 0..29). Steps reference scenes, they hold no channel values.
    public const int MaxChaseSteps = 240;

    public static int StepToScene(byte step) => (step & 0x1F) * ScenesPerBank + (step >> 5);
    public static byte SceneToStep(int index) => (byte)((index % ScenesPerBank) << 5 | index / ScenesPerBank);

    /// <summary>Scene indices (bank*8 + scene) of the chase steps, in playback order.</summary>
    public List<int> ChaseSteps(int chase)
    {
        int o = ChaseBase + chase * BlockSize;
        int n = Data[o];
        var l = new List<int>();
        if (n == 0 || n > MaxChaseSteps) return l;
        for (int i = 0; i < n; i++)
        {
            int s = StepToScene(Data[o + 1 + i]);
            if (s < SceneCount) l.Add(s);
        }
        return l;
    }

    /// <summary>True when the block has the structure the console writes (count, steps, ~count, 99 66).</summary>
    public bool ChaseLooksValid(int chase)
    {
        int o = ChaseBase + chase * BlockSize;
        int n = Data[o];
        if (n == 0) return true;
        if (n > MaxChaseSteps) return false;
        return Data[o + 1 + n] == (byte)~n && Data[o + 2 + n] == 0x99 && Data[o + 3 + n] == 0x66;
    }

    public void SetChaseSteps(int chase, IReadOnlyList<int> scenes)
    {
        if (scenes.Count > MaxChaseSteps) throw new ArgumentException($"Ein Chase hat höchstens {MaxChaseSteps} Steps.");
        int o = ChaseBase + chase * BlockSize;
        Array.Fill(Data, (byte)0xFF, o, BlockSize);
        int n = scenes.Count;
        Data[o] = (byte)n;
        if (n > 0)
        {
            for (int i = 0; i < n; i++) Data[o + 1 + i] = SceneToStep(scenes[i]);
            Data[o + 1 + n] = (byte)~n;
            Data[o + 2 + n] = 0x99;
            Data[o + 3 + n] = 0x66;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public int RecordedSceneCount
    {
        get { int n = 0; for (int i = 0; i < SceneCount; i++) if (IsRecorded(i)) n++; return n; }
    }

    public Dc192Image Clone() => new(Data);

    public static string SceneName(int index) => $"Bank {index / ScenesPerBank + 1} · Szene {index % ScenesPerBank + 1}";
}
