using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dc192Control.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dc192Control;

/// <summary>Bridge page: first installation of the bridge firmware over USB (Core/UsbFlash.cs).</summary>
public sealed partial class MainWindow
{
    private async void FwInstall_Click(object sender, RoutedEventArgs e)
    {
        if (FirmwareSet.Bundled("c3") == null && FirmwareSet.Bundled("s3") == null)
        {
            ShowInfo("Diese App-Version enthält keine Bridge-Firmware. Bitte die App aus einem GitHub-Release verwenden.", InfoBarSeverity.Error, "Bridge einrichten");
            return;
        }
        _busy++;    // no reconnect attempts on the same COM port meanwhile
        FwInstallButton.IsEnabled = false;
        try { await ShowUsbInstallAsync(); }
        catch (Exception ex) { ShowInfo(ex.Message, InfoBarSeverity.Error, "Bridge einrichten"); }
        finally { _busy--; FwInstallButton.IsEnabled = true; }
    }

    private async Task ShowUsbInstallAsync()
    {
        var intro = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = "1. Die Bridge aus dem Pult ziehen und per USB an diesen PC stecken.\n" +
                   "2. Erscheint sie nicht in der Liste: wieder ausstecken, BOOT-Taste gedrückt halten, einstecken, loslassen. Beim ESP32-C3 mit vorhandener Bridge-Firmware ist das immer nötig.\n" +
                   "3. Anschluss prüfen und „Installieren“ drücken.",
        };
        var ports = new ComboBox { Header = "Anschluss", HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = "Kein Board gefunden – bitte einstecken" };
        var erase = new CheckBox { Content = "Einstellungen der Bridge zurücksetzen (WLAN, Namen, Pins)" };
        var warn = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.8, Text = "Alles, was bisher auf dem Board läuft, wird überschrieben." };
        var bar = new ProgressBar { Maximum = 1, Visibility = Visibility.Collapsed };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var panel = new StackPanel { Spacing = 12, Width = 480 };
        foreach (var c in new UIElement[] { intro, ports, erase, warn, bar, status }) panel.Children.Add(c);

        var dlg = new ContentDialog
        {
            Title = "Neue Bridge per USB einrichten", Content = panel, PrimaryButtonText = "Installieren", CloseButtonText = "Abbrechen",
            DefaultButton = ContentDialogButton.Primary, IsPrimaryButtonEnabled = false, XamlRoot = Content.XamlRoot,
        };

        bool running = false, userChose = false, filling = false;
        CancellationTokenSource? cts = null;

        void Refresh()
        {
            if (running) return;
            var list = UsbPort.List();
            if (ports.Items.OfType<UsbPort>().SequenceEqual(list)) return;
            var old = ports.SelectedItem as UsbPort;
            filling = true;
            ports.Items.Clear();
            foreach (var p in list) ports.Items.Add(p);
            // Only a board with an ESP's own USB connector is chosen automatically; any other port is the user's decision.
            var keep = userChose ? list.FirstOrDefault(p => p == old) : null;
            if (keep == null) userChose = false;
            var esp = list.Where(p => p.NativeEsp).ToList();
            ports.SelectedItem = keep ?? (esp.Count == 1 ? esp[0] : null);
            filling = false;
            dlg.IsPrimaryButtonEnabled = ports.SelectedItem != null;
        }
        ports.SelectionChanged += (_, _) =>
        {
            if (filling) return;
            userChose = ports.SelectedItem != null;
            dlg.IsPrimaryButtonEnabled = !running && ports.SelectedItem != null;
        };

        dlg.PrimaryButtonClick += async (_, a) =>
        {
            a.Cancel = true;    // the dialog stays open and shows the progress
            if (running || ports.SelectedItem is not UsbPort port) return;
            running = true;
            dlg.IsPrimaryButtonEnabled = ports.IsEnabled = erase.IsEnabled = false;
            bar.Visibility = Visibility.Visible;
            bar.ShowError = false;
            bar.IsIndeterminate = true;
            status.Text = "Suche den ESP32 …";
            if (_bridge is SerialBridge) { _bridge.Dispose(); _bridge = null; UpdateFirmwareInfo(null); ConnStatus.Text = "Getrennt."; }
            cts = new CancellationTokenSource();
            bool reset = erase.IsChecked == true;
            AppLog($"USB-Installation an {port}");
            var prog = new Progress<(double Done, string Step)>(v =>
            {
                if (!running) return;
                bar.IsIndeterminate = false;
                bar.Value = v.Done;
                status.Text = $"{v.Step} {v.Done:P0}";
            });
            try
            {
                var (chip, version) = await Task.Run(() => UsbInstall(port, reset, prog, cts.Token));
                running = false;
                AppLog($"USB-Installation fertig: {FirmwareFile.BoardName(chip.Board)} {chip.Mac}, {chip.FlashSize >> 20} MB, Firmware {version}");
                bar.IsIndeterminate = false;
                bar.Value = 1;
                intro.Visibility = ports.Visibility = erase.Visibility = warn.Visibility = Visibility.Collapsed;
                status.Text = $"Firmware {version} ist auf dem {FirmwareFile.BoardName(chip.Board)} installiert und geprüft.\n\n" +
                    "So geht es weiter:\n" +
                    "1. Bridge ausstecken und ohne BOOT-Taste in die vordere „USB PORT“-Buchse des Pults stecken.\n" +
                    "2. Eine neue Bridge öffnet das WLAN „DC192-Bridge“ (Passwort dc192bridge) und ist per Bluetooth sichtbar. Damit verbinden: hier „Bluetooth“ oder „WLAN“ mit der Adresse 192.168.4.1 wählen.\n" +
                    "3. Unter „Bridge-Einstellungen“ dein Heimnetz und eigene Passwörter eintragen.\n\n" +
                    "Waren schon Einstellungen gespeichert, meldet sich die Bridge wie bisher.";
                dlg.PrimaryButtonText = "";
                dlg.CloseButtonText = "Fertig";
            }
            catch (Exception ex)
            {
                running = false;
                bool cancelled = ex is OperationCanceledException;
                string msg = cancelled ? "Abgebrochen. War das Schreiben schon im Gang, startet das Board erst nach einer vollständigen Installation wieder."
                    : ex is UnauthorizedAccessException ? $"{port.Name} ist belegt. Andere Programme schließen, die den Anschluss benutzen, oder das Board neu einstecken."
                    : ex is EspRomLoader.LoaderException ? ex.Message
                    : $"Verbindung zum Board verloren ({ex.Message.TrimEnd('.')}). Neu einstecken und noch einmal versuchen.";
                AppLog("USB-Installation: " + msg);
                bar.IsIndeterminate = false;
                bar.ShowError = !cancelled;
                if (cancelled) bar.Visibility = Visibility.Collapsed;
                status.Text = msg;
                ports.IsEnabled = erase.IsEnabled = true;
                dlg.PrimaryButtonText = "Noch einmal versuchen";
                Refresh();
                dlg.IsPrimaryButtonEnabled = ports.SelectedItem != null;
            }
            finally { cts.Dispose(); cts = null; }
        };
        dlg.Closing += (_, a) =>
        {
            if (!running) return;
            a.Cancel = true;        // stop cleanly first, then the dialog can be closed
            status.Text = "Breche ab …";
            cts?.Cancel();
        };

        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(1);
        timer.Tick += (_, _) => Refresh();
        Refresh();
        timer.Start();
        try { await dlg.ShowAsync(); }
        finally { timer.Stop(); }
    }

    private static (EspChip Chip, string Version) UsbInstall(UsbPort port, bool eraseSettings, IProgress<(double, string)> progress, CancellationToken ct)
    {
        using var loader = new EspRomLoader(new EspSerialPort(port));
        var chip = loader.Connect(ct);
        var set = FirmwareSet.Bundled(chip.Board)
            ?? throw new EspRomLoader.LoaderException($"Diese App enthält keine Firmware für den {FirmwareFile.BoardName(chip.Board)}. Es wurde nichts geschrieben.");
        loader.Install(chip, set, eraseSettings, progress, ct);
        loader.Restart();
        return (chip, set.App.Version);
    }
}
