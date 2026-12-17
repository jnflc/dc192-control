using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Dc192Control.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace Dc192Control;

/// <summary>Page "KI-Zugriff": the MCP server, through which an AI of the user's choice edits scenes in this app.</summary>
public sealed partial class MainWindow : IMcpHost
{
    private const int MaxUndo = 50;
    private const string BridgeImageLoaded = "Abbild aus der Bridge geladen";
    private sealed record AiChange(string What, byte[] Image, string Devices, byte[] ImageAfter, string DevicesAfter, int LiveChannel);

    private readonly List<AiChange> _aiUndo = new();
    private McpServer? _mcp;
    private bool _aiUpdating;

    private void BuildAiPage()
    {
        AiBarSlot.Children.Add(MakeConsoleBar());
        _aiUpdating = true;
        AiSwitch.IsOn = _settings.McpEnabled;
        AiLiveSwitch.IsOn = _settings.McpLive;
        _aiUpdating = false;
        if (_settings.McpEnabled) StartMcp();
        UpdateAiPage();
    }

    private void StartMcp()
    {
        if (_settings.McpToken.Length == 0) { _settings.McpToken = McpServer.NewToken(); _settings.Save(); }
        _mcp?.Dispose();
        _mcp = new McpServer(CallToolAsync, _settings.McpToken, _settings.McpPort);
        try { _mcp.Start(); AiError.IsOpen = false; }
        catch (Exception ex)
        {
            _mcp = null;
            AiError.Message = $"Der Anschluss {_settings.McpPort} ist belegt. Läuft die App schon einmal? ({ex.Message})";
            AiError.IsOpen = true;
        }
    }

    private void UpdateAiPage()
    {
        AiDetails.Visibility = _settings.McpEnabled ? Visibility.Visible : Visibility.Collapsed;
        AiUrl.Text = $"http://127.0.0.1:{_settings.McpPort}/mcp";
        AiUndoButton.IsEnabled = _aiUndo.Count > 0;
        AiUndoButton.Content = _aiUndo.Count > 0 ? $"Zurücknehmen: {_aiUndo[^1].What}" : "Keine KI-Änderung zum Zurücknehmen";
    }

    private void AiSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_aiUpdating) return;
        _settings.McpEnabled = AiSwitch.IsOn;
        if (AiSwitch.IsOn) StartMcp();
        else { _mcp?.Dispose(); _mcp = null; AiError.IsOpen = false; }
        _settings.Save();
        UpdateAiPage();
    }

    private void AiLiveSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_aiUpdating) return;
        _settings.McpLive = AiLiveSwitch.IsOn;
        _settings.Save();
    }

    private void CopyText(string text, string what)
    {
        var p = new DataPackage();
        p.SetText(text);
        Clipboard.SetContent(p);
        ShowInfo($"{what} kopiert.", InfoBarSeverity.Success);
    }

    /// <summary>The usual "mcpServers" block for programs that start the server themselves; it contains no key.</summary>
    private void AiCopyConfig_Click(object sender, RoutedEventArgs e)
        => CopyText(new JsonObject
        {
            ["mcpServers"] = new JsonObject { ["dc192"] = new JsonObject { ["command"] = Environment.ProcessPath, ["args"] = new JsonArray("--mcp") } }
        }.ToJsonString(new System.Text.Json.JsonSerializerOptions(McpServer.Json) { WriteIndented = true }), "Konfiguration");

    private void AiCopyClaude_Click(object sender, RoutedEventArgs e)
        => CopyText($"claude mcp add --scope user dc192 -- \"{Environment.ProcessPath}\" --mcp", "Befehl");

    private void AiCopyUrl_Click(object sender, RoutedEventArgs e) => CopyText(AiUrl.Text, "Adresse");
    private void AiCopyToken_Click(object sender, RoutedEventArgs e) => CopyText(_settings.McpToken, "Schlüssel");

    private async void AiNewToken_Click(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmAsync("Neuer Schlüssel", "Programme, die sich über die Adresse verbinden, brauchen danach den neuen Schlüssel.", "Erzeugen")) return;
        _settings.McpToken = "";
        StartMcp();
        UpdateAiPage();
    }

    private async void AiUndo_Click(object sender, RoutedEventArgs e)
    {
        try { ((IMcpHost)this).Undo(false); }
        catch (McpToolException)
        {
            if (!await ConfirmAsync("KI-Änderung zurücknehmen", "Seit der letzten KI-Änderung wurde noch etwas bearbeitet. Das geht dabei auch verloren.", "Zurücknehmen")) return;
            if (_aiUndo.Count > 0) ((IMcpHost)this).Undo(true);
        }
    }

    /// <summary>Called from the server's threads; tools run one after another on the UI thread.</summary>
    private Task<JsonNode?> CallToolAsync(string name, JsonObject args)
    {
        var done = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool queued = DispatcherQueue.TryEnqueue(async () =>
        {
            try { done.SetResult(await McpTools.CallAsync(name, args, this)); }
            catch (Exception ex) { done.SetException(ex); }
        });
        if (!queued) done.SetException(new InvalidOperationException("The app is closing."));
        return done.Task;
    }

    private void AiLogAdd(string text)
    {
        AiLog.Items.Insert(0, $"{DateTime.Now:HH:mm:ss}  {text}");
        while (AiLog.Items.Count > 100) AiLog.Items.RemoveAt(AiLog.Items.Count - 1);
        UpdateAiPage();
    }

    private void RequireIdle()
    {
        if (_busy > 0) throw new McpToolException("The app is transferring data right now. Try again when that is finished");
    }

    // ----- IMcpHost -----
    Dc192Image IMcpHost.Image => _img;
    IReadOnlyList<Device> IMcpHost.Devices => _devices;
    string IMcpHost.BridgeText => _bridge?.Description ?? "not connected";
    bool IMcpHost.LiveAllowed => _settings.McpLive;

    void IMcpHost.Commit(string what, Dc192Image? image, List<Device>? devices)
    {
        RequireIdle();
        var before = (byte[])_img.Data.Clone();
        var devBefore = Device.Export(_devices);
        NewUndoStep();
        if (image != null) ReplaceImage(image);
        if (devices != null) ReplaceDevices(devices);
        _aiUndo.Add(new AiChange(what, before, devBefore, (byte[])_img.Data.Clone(), Device.Export(_devices), _settings.MidiChannel));
        if (_aiUndo.Count > MaxUndo) _aiUndo.RemoveAt(0);
        AiLogAdd(what);
        ShowInfo(what + ".", InfoBarSeverity.Informational, "KI", action: ("Zurücknehmen", () => AiUndo_Click(this, new RoutedEventArgs())));
    }

    string IMcpHost.Undo(bool force)
    {
        RequireIdle();
        if (_aiUndo.Count == 0) throw new McpToolException("There is no change to undo");
        var c = _aiUndo[^1];
        if (!force && (!_img.Data.AsSpan().SequenceEqual(c.ImageAfter) || Device.Export(_devices) != c.DevicesAfter))
            throw new McpToolException("The user has edited something since the last AI change; undoing would discard that as well. Ask the user, then use force");
        _aiUndo.RemoveAt(_aiUndo.Count - 1);
        NewUndoStep();
        ReplaceImage(new Dc192Image(c.Image));
        if (c.What == BridgeImageLoaded) AdoptMidiChannel(c.LiveChannel);
        if (Device.Export(_devices) != c.Devices) ReplaceDevices(Device.ImportOrEmpty(c.Devices));
        AiLogAdd("Zurückgenommen: " + c.What);
        ShowInfo("Zurückgenommen: " + c.What, InfoBarSeverity.Informational, "KI");
        return c.What;
    }

    private void ReplaceDevices(List<Device> devices)
    {
        _devices = devices;
        _editDev = null;
        SaveDevices();
        RefreshDeviceList(null);
        RebuildDeviceCards();
        LoadScene();
    }

    async Task<string> IMcpHost.LoadFromBridgeAsync()
    {
        RequireIdle();
        if (_bridge is not { } b) throw new McpToolException("No bridge is connected");
        if (!(await b.GetStatusAsync()).ImageValid) throw new McpToolException("The bridge has no stored image yet. The user has to read the console first");
        var img = new Dc192Image(await b.GetImageAsync());
        if (!img.LooksValid) throw new McpToolException("The image in the bridge is not a DC-192 memory image");
        ((IMcpHost)this).Commit(BridgeImageLoaded, img, null);
        AdoptMidiChannel(img.MidiChannel);
        return $"Loaded: {img.RecordedSceneCount} recorded scenes, MIDI channel {img.MidiChannel}";
    }

    void IMcpHost.AskToSend()
    {
        RequireIdle();
        if (Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(Content.XamlRoot).Any(p => p.Child is ContentDialog))
            throw new McpToolException("A dialog is already open in the app");
        if (_bridge == null) throw new McpToolException("No bridge is connected");
        AiLogAdd("Senden angefragt");
        Activate();
        WriteConsole_Click(this, new RoutedEventArgs());
    }

    Task IMcpHost.PlayNoteAsync(int note)
    {
        RequireIdle();
        if (MidiOutBox.SelectedItem as string == BridgeMidiName && _bridge == null) throw new McpToolException("No bridge is connected");
        AiLogAdd("Live: " + Dc192Midi.Describe(note));
        return SendNoteAsync(note);
    }
}
