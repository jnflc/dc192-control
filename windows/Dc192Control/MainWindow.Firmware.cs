using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Dc192Control.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;

namespace Dc192Control;

/// <summary>Bridge page: firmware update over the current connection (WLAN, USB or Bluetooth).</summary>
public sealed partial class MainWindow
{
    private BridgeStatus? _fwStatus;
    private bool _fwBusy;
    private readonly Dictionary<string, FirmwareFile?> _bundled = new();

    private FirmwareFile? BundledFirmware(string key)
    {
        if (!_bundled.TryGetValue(key, out var f)) _bundled[key] = f = FirmwareFile.Bundled(key);
        return f;
    }

    /// <summary>Shows bridge and app firmware versions and enables the update buttons.</summary>
    private void UpdateFirmwareInfo(BridgeStatus? st)
    {
        _fwStatus = st;
        if (_fwBusy) return;
        FwFileButton.IsEnabled = st?.Ota == true;
        FwUpdateButton.IsEnabled = false;
        FwUpdateButton.Content = "Firmware aktualisieren";
        if (st == null)
        {
            FwInfo.Text = "Nicht verbunden. Sobald die App mit der Bridge verbunden ist, steht hier ihre Firmware-Version.";
            return;
        }
        var key = FirmwareFile.BoardKey(st);
        var b = BundledFirmware(key);
        var text = $"In der Bridge: Firmware {st.Firmware} ({st.Board})." + (b != null ? $" In dieser App enthalten: {b.Version}." : "");
        if (!st.Ota)
            text += "\nDiese Firmware kann sich noch nicht selbst aktualisieren. Einmal mit „Neue Bridge per USB einrichten …“ installieren, danach geht jedes weitere Update über die Verbindung.";
        else if (b == null)
            text += "\nDiese App-Version enthält keine Firmware für dieses Board. Mit „Andere Datei …“ kannst du eine „…-app.bin“ aus einem Release aufspielen.";
        else
        {
            int c = FirmwareFile.Compare(b.Version, st.Firmware);
            FwUpdateButton.IsEnabled = c >= 0;
            FwUpdateButton.Content = c > 0 ? $"Auf {b.Version} aktualisieren" : "Erneut aufspielen";
            text += c > 0 ? "\nEine neuere Firmware ist verfügbar." : c == 0 ? "\nDie Firmware ist aktuell." : "\nDie Bridge hat eine neuere Firmware als diese App.";
        }
        FwInfo.Text = text;
    }

    private async void FwUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_fwStatus is BridgeStatus st && BundledFirmware(FirmwareFile.BoardKey(st)) is FirmwareFile fw) await RunFirmwareUpdateAsync(fw);
    }

    private async void FwFile_Click(object sender, RoutedEventArgs e)
    {
        var p = new FileOpenPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(p, Hwnd);
        p.FileTypeFilter.Add(".bin");
        var f = await p.PickSingleFileAsync();
        if (f == null) return;
        FirmwareFile fw;
        try { fw = FirmwareFile.Parse(await File.ReadAllBytesAsync(f.Path), f.Name); }
        catch (Exception ex) { ShowInfo(ex.Message, InfoBarSeverity.Error, "Firmware-Datei"); return; }
        await RunFirmwareUpdateAsync(fw);
    }

    private async Task RunFirmwareUpdateAsync(FirmwareFile fw)
    {
        if (_bridge is not IBridge b || _fwStatus is not BridgeStatus st) { ShowInfo("Nicht mit der Bridge verbunden.", InfoBarSeverity.Warning); return; }
        var key = FirmwareFile.BoardKey(st);
        if (fw.Board != key)
        {
            ShowInfo($"Die Datei ist für {FirmwareFile.BoardName(fw.Board)}, die Bridge ist ein {FirmwareFile.BoardName(key)}.", InfoBarSeverity.Error, "Falsche Firmware");
            return;
        }
        string duration = b switch { BleBridge => "2 bis 4 Minuten", SerialBridge => "etwa eine halbe Minute", _ => "etwa 20 Sekunden" };
        string older = FirmwareFile.Compare(fw.Version, st.Firmware) < 0 ? $" Achtung: {fw.Version} ist älter als die jetzige Version." : "";
        if (!await ConfirmAsync($"Firmware {fw.Version} aufspielen?",
                $"Die Bridge ({st.Board}, jetzt {st.Firmware}) wird über {b.Description} aktualisiert und startet danach neu. Das dauert {duration}.{older} " +
                "Die Bridge dabei nicht ausstecken. Die Einstellungen bleiben erhalten; bricht die Übertragung ab, läuft die bisherige Firmware weiter.",
                "Aktualisieren")) return;

        _fwBusy = true;
        _busy++;
        FwUpdateButton.IsEnabled = FwFileButton.IsEnabled = false;
        FwProgress.Value = 0;
        FwProgress.IsIndeterminate = false;
        FwProgress.Visibility = Visibility.Visible;
        AppLog($"Firmware-Update {st.Firmware} → {fw.Version} ({fw.Source}) über {b.Description}");
        try
        {
            var prog = new Progress<double>(v => { FwProgress.Value = v; FwInfo.Text = $"Übertrage Firmware {fw.Version} … {v:P0}"; });
            await b.UpdateFirmwareAsync(fw.Data, prog);
            AppLog("Firmware übertragen, Bridge startet neu");
            FwInfo.Text = "Firmware übertragen. Die Bridge startet neu …";
            FwProgress.IsIndeterminate = true;

            // The bridge restarts: drop the link and connect again the same way.
            _bridge?.Dispose();
            _bridge = null;
            await Task.Delay(5000);
            BridgeStatus? now = null;
            for (int i = 0; i < 12 && now == null; i++)
            {
                if (await TryConnectAsync(true)) now = _fwStatus;
                else await Task.Delay(3000);
            }
            if (now == null)
                ShowInfo("Die Firmware ist übertragen, aber die Bridge meldet sich noch nicht. Die App verbindet sich automatisch, sobald sie wieder da ist.", InfoBarSeverity.Warning, "Firmware-Update");
            else if (now.Firmware == fw.Version)
                ShowInfo($"Die Bridge läuft jetzt mit Firmware {fw.Version}.", InfoBarSeverity.Success, "Firmware-Update");
            else
                ShowInfo($"Die Bridge meldet weiterhin Firmware {now.Firmware}. Sie hat die neue Firmware vermutlich nicht gestartet; Details unter „Diagnose …“ → Protokoll.", InfoBarSeverity.Warning, "Firmware-Update");
        }
        catch (Exception ex)
        {
            AppLog("Firmware-Update fehlgeschlagen: " + ex.Message);
            ShowInfo(ex.Message, InfoBarSeverity.Error, "Firmware-Update fehlgeschlagen");
        }
        finally
        {
            _busy--;
            _fwBusy = false;
            FwProgress.IsIndeterminate = false;
            FwProgress.Visibility = Visibility.Collapsed;
            UpdateFirmwareInfo(_bridge == null ? null : _fwStatus);
        }
    }
}
