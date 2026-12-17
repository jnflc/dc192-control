using System;
using System.Collections.Generic;
using System.Linq;
using Dc192Control.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dc192Control;

/// <summary>Page "Pult-Einstellungen" and the console buttons that every page shows.</summary>
public sealed partial class MainWindow
{
    private sealed record AxisRow(int Fixture, JoystickAxis Axis, ComboBox Coarse, ComboBox Fine, CheckBox Reverse);

    private readonly List<AxisRow> _axisRows = new();
    private bool _settingsUpdating;

    private readonly List<AppBarButton> _sendButtons = new();
    /// <summary>Shows on every page whether a bridge is connected; a click leads to the page "Bridge".</summary>
    private readonly List<AppBarButton> _bridgeButtons = new();
    private DispatcherQueueTimer? _bridgeTimer;
    private bool? _bridgeShown;
    private byte[]? _consoleImage;   // last image read from or sent to the console
    private static string ConsoleCopy => System.IO.Path.Combine(AppSettings.Dir, "pultstand.bin");

    /// <summary>Same commands on every page. Everything that concerns just one page is on that page.</summary>
    private CommandBar MakeConsoleBar(bool undo = true)
    {
        var bar = new CommandBar
        {
            DefaultLabelPosition = CommandBarDefaultLabelPosition.Right,
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent),
            HorizontalAlignment = HorizontalAlignment.Right,
            OverflowButtonVisibility = CommandBarOverflowButtonVisibility.Auto
        };
        AppBarButton Make(string label, string glyph, RoutedEventHandler? click)
        {
            var b = new AppBarButton { Label = label, Icon = new FontIcon { Glyph = glyph } };
            if (click != null) b.Click += click;
            bar.PrimaryCommands.Add(b);
            return b;
        }
        var file = new MenuFlyout();
        void Item(string text, RoutedEventHandler click)
        {
            var it = new MenuFlyoutItem { Text = text };
            it.Click += click;
            file.Items.Add(it);
        }
        Item("Als Datei sichern …", Save_Click);
        Item("Datei öffnen …", Open_Click);
        file.Items.Add(new MenuFlyoutSeparator());
        Item("Letzten Pult-Stand aus der Bridge laden …", LoadBridgeImage_Click);
        file.Items.Add(new MenuFlyoutSeparator());
        Item("Neu anfangen …", StartOver_Click);

        if (undo)
        {
            AppBarButton Small(string label, string glyph, string keys, Action run)
            {
                var b = Make(label, glyph, (_, _) => run());
                b.LabelPosition = CommandBarLabelPosition.Collapsed;
                b.IsEnabled = false;
                b.Width = 44;
                ToolTipService.SetToolTip(b, $"{label} ({keys})");
                return b;
            }
            _undoButtons.Add((Small("Rückgängig", "\uE7A7", "Strg+Z", Undo), Small("Wiederholen", "\uE7A6", "Strg+Y", Redo)));
            bar.PrimaryCommands.Add(new AppBarSeparator());
        }
        var bridge = Make("Keine Bridge", "\uE701", (_, _) => Nav.SelectedItem = Nav.MenuItems.OfType<NavigationViewItem>().First(i => (string)i.Tag == "connection"));
        _bridgeButtons.Add(bridge);
        bar.PrimaryCommands.Add(new AppBarSeparator());
        Make("Vom Pult lesen", "\uE896", ReadConsole_Click);
        _sendButtons.Add(Make("An Pult senden", "\uE898", WriteConsole_Click));
        Make("Sicherung", "\uE74E", null).Flyout = file;
        return bar;
    }

    /// <summary>Starts over with an empty app. Nothing is cleared unless the backup was written; console and connection stay as they are.</summary>
    private async void StartOver_Click(object sender, RoutedEventArgs e)
    {
        var choice = new RadioButtons { SelectedIndex = 0 };
        choice.Items.Add("Szenen und Chases leeren (Geräte und Pult-Einstellungen bleiben)");
        choice.Items.Add("Alles leeren, auch Geräte und Pult-Einstellungen");
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(choice);
        panel.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = "Die App sichert vorher den jetzigen Stand. Am Pult ändert sich nichts, bis du „An Pult senden“ wählst. Die Verbindung zur Bridge bleibt eingerichtet."
        });
        var dlg = new ContentDialog
        {
            Title = "Neu anfangen?", Content = panel, PrimaryButtonText = "Leeren", CloseButtonText = "Abbrechen",
            DefaultButton = ContentDialogButton.Close, XamlRoot = Content.XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        bool everything = choice.SelectedIndex == 1;
        var name = $"vor-neuanfang_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}";
        try
        {
            System.IO.Directory.CreateDirectory(BackupDir);
            System.IO.File.WriteAllBytes(System.IO.Path.Combine(BackupDir, name + ".bin"), _img.Data);
            if (everything && _devices.Count > 0) System.IO.File.WriteAllText(System.IO.Path.Combine(BackupDir, name + "_geraete.json"), Device.Export(_devices));
        }
        catch (Exception ex)
        {
            ShowInfo("Die Sicherung konnte nicht gespeichert werden: " + ex.Message, InfoBarSeverity.Error, "Nichts geändert");
            return;
        }
        var img = everything ? new Dc192Image() : _img.WithoutScenesAndChases();
        BankBox.SelectedIndex = 0;
        _bank = _scene = 0;
        NewUndoStep();
        ReplaceImage(img);
        if (everything) ReplaceDevices(new List<Device>());
        ShowInfo($"Der bisherige Stand liegt in {BackupDir} ({name}). Am Pult hat sich nichts geändert.", InfoBarSeverity.Success,
            everything ? "Die App ist jetzt leer" : "Szenen und Chases sind geleert", undo: true);
    }

    private bool? InSync => _consoleImage == null ? null : _consoleImage.AsSpan().SequenceEqual(_img.Data);

    private void MarkSynced(byte[] data)
    {
        _consoleImage = (byte[])data.Clone();
        try { System.IO.File.WriteAllBytes(ConsoleCopy, data); } catch { }
        UpdateSyncState();
    }

    /// <summary>Shows on every page whether the console still lacks changes made here.</summary>
    private void UpdateSyncState()
    {
        bool changed = InSync == false;
        foreach (var b in _sendButtons)
        {
            if (changed) b.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorCautionBrush"];
            else b.ClearValue(Control.ForegroundProperty);
            ToolTipService.SetToolTip(b, changed ? "Du hast Änderungen, die noch nicht am Pult sind." : "Ersetzt den ganzen Speicher des Pults mit dem Stand dieser App.");
        }
        UpdateBridgeButtons();
        TitleState.Text = $"· {Dc192Image.SceneName(SceneIdx)} · {_img.RecordedSceneCount} Szenen belegt · {(_bridge?.Description ?? "keine Bridge")}" +
                          (changed ? " · Änderungen noch nicht am Pult" : "");
    }

    private void UpdateBridgeButtons()
    {
        bool on = _bridge != null;
        if (_bridgeShown == on || _bridgeButtons.Count == 0) return;
        _bridgeShown = on;
        foreach (var b in _bridgeButtons)
        {
            b.Label = on ? "Bridge verbunden" : "Keine Bridge";
            if (on) b.ClearValue(Control.ForegroundProperty);
            else b.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorCautionBrush"];
            ToolTipService.SetToolTip(b, on ? $"{_bridge!.Description}. Klick öffnet die Seite „Bridge“." : "Ohne Bridge gehen Lesen, Senden und Live nicht. Klick öffnet die Seite „Bridge“.");
        }
        UpdateSyncState();
    }

    private void BuildConsolePage()
    {
        foreach (var slot in new[] { ScenesBarSlot, OverviewBarSlot, DevicesBarSlot, ChasesBarSlot, SettingsBarSlot }) slot.Children.Add(MakeConsoleBar());
        foreach (var slot in new[] { ControlBarSlot, ConnectionBarSlot, HelpBarSlot }) slot.Children.Add(MakeConsoleBar(false));
        // Connecting and losing the bridge happen in many places; a cheap look once a second catches all of them.
        _bridgeTimer = DispatcherQueue.CreateTimer();
        _bridgeTimer.Interval = TimeSpan.FromSeconds(1);
        _bridgeTimer.Tick += (_, _) => UpdateBridgeButtons();
        _bridgeTimer.Start();
        UpdateBridgeButtons();

        for (int c = 1; c <= 16; c++) ConsoleMidiBox.Items.Add($"Kanal {c}");
        JoystickGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        string[] heads = { "", "Pan", "Pan fein", "umgekehrt", "Tilt", "Tilt fein", "umgekehrt" };
        for (int i = 0; i < heads.Length; i++)
        {
            JoystickGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var t = new TextBlock { Text = heads[i], FontSize = 12, Opacity = 0.7 };
            Grid.SetColumn(t, i);
            JoystickGrid.Children.Add(t);
        }
        for (int f = 0; f < Dc192Image.Fixtures; f++)
        {
            JoystickGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var name = new TextBlock { Text = $"FIXTURE {f + 1}", VerticalAlignment = VerticalAlignment.Center, MinWidth = 84 };
            Grid.SetRow(name, f + 1);
            JoystickGrid.Children.Add(name);
            AddAxis(f, JoystickAxis.Pan, 1);
            AddAxis(f, JoystickAxis.Tilt, 4);
        }
        LoadConsoleSettings();
    }

    private void AddAxis(int fixture, JoystickAxis axis, int column)
    {
        string label = $"FIXTURE {fixture + 1} {axis}";
        ComboBox Box(string what)
        {
            var b = new ComboBox { Width = 92 };
            b.Items.Add("–");
            for (int c = 1; c <= 16; c++) b.Items.Add($"{c}");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(b, $"{label} {what}");
            return b;
        }
        var row = new AxisRow(fixture, axis, Box("Kanal"), Box("Feinkanal"), new CheckBox { MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Center });
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(row.Reverse, $"{label} umgekehrt");
        int i = 0;
        foreach (var c in new FrameworkElement[] { row.Coarse, row.Fine, row.Reverse })
        {
            Grid.SetRow(c, fixture + 1);
            Grid.SetColumn(c, column + i++);
            JoystickGrid.Children.Add(c);
        }
        row.Coarse.SelectionChanged += (_, _) => SaveAxis(row);
        row.Fine.SelectionChanged += (_, _) => SaveAxis(row);
        row.Reverse.Click += (_, _) => SaveAxis(row);
        _axisRows.Add(row);
    }

    private void SaveAxis(AxisRow r)
    {
        if (_settingsUpdating) return;
        _img.SetJoystick(r.Fixture, r.Axis, new JoystickAssignment(r.Coarse.SelectedIndex, r.Fine.SelectedIndex, r.Reverse.IsChecked == true));
        UpdateAxis(r);
        UpdateBothHint();
    }

    private void UpdateAxis(AxisRow r)
    {
        // Without a channel there is nothing to reverse (the console has no separate flag for it).
        r.Reverse.IsEnabled = r.Coarse.SelectedIndex > 0 || r.Fine.SelectedIndex > 0;
        if (!r.Reverse.IsEnabled) r.Reverse.IsChecked = false;
    }

    private void UpdateBothHint()
    {
        var both = _axisRows.Where(r => _img.HasBothDirections(r.Fixture, r.Axis)).Select(r => $"FIXTURE {r.Fixture + 1} {r.Axis}").ToList();
        JoystickBoth.IsOpen = both.Count > 0;
        JoystickBoth.Message = $"Normal und umgekehrt zugleich belegt: {string.Join(", ", both)}. Hier steht nur die normale Zuordnung. Wenn du sie änderst, entfällt die umgekehrte.";
    }

    /// <summary>Shows the settings stored in the current image.</summary>
    private void LoadConsoleSettings()
    {
        _settingsUpdating = true;
        ConsoleMidiBox.SelectedIndex = _img.MidiChannel - 1;
        ConsoleFadeBox.SelectedIndex = _img.FadeAll ? 0 : 1;
        foreach (var r in _axisRows)
        {
            var a = _img.GetJoystick(r.Fixture, r.Axis);
            r.Coarse.SelectedIndex = a.Coarse;
            r.Fine.SelectedIndex = a.Fine;
            r.Reverse.IsChecked = a.Reverse;
            UpdateAxis(r);
        }
        UpdateBothHint();
        _settingsUpdating = false;
    }

    private void ConsoleMidiBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_settingsUpdating && ConsoleMidiBox.SelectedIndex >= 0) _img.MidiChannel = ConsoleMidiBox.SelectedIndex + 1;
    }

    private void ConsoleFadeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_settingsUpdating && ConsoleFadeBox.SelectedIndex >= 0) _img.FadeAll = ConsoleFadeBox.SelectedIndex == 0;
    }

    private void JoystickClear_Click(object sender, RoutedEventArgs e)
    {
        for (int f = 0; f < Dc192Image.Fixtures; f++) _img.ClearJoystick(f);
        LoadConsoleSettings();
    }

    /// <summary>The live page must use the channel the console listens on.</summary>
    private void AdoptMidiChannel(int channel)
    {
        MidiChannelBox.Value = channel;
        if (_settings.MidiChannel == channel) return;
        _settings.MidiChannel = channel;
        _settings.Save();
    }

    private async void LoadBridgeImage_Click(object sender, RoutedEventArgs e)
    {
        if (!await EnsureBridgeAsync()) return;
        var b = _bridge!;
        try
        {
            if (!(await b.GetStatusAsync()).ImageValid)
            {
                ShowInfo("In der Bridge liegt noch kein Pult-Stand. Lies zuerst das Pult.", InfoBarSeverity.Warning);
                return;
            }
        }
        catch (Exception ex) { ShowInfo(ex.Message, InfoBarSeverity.Error, "Bridge"); return; }
        if (!await ConfirmAsync("Letzten Pult-Stand laden",
                "Die Bridge hebt den zuletzt gelesenen oder gesendeten Pult-Stand auf. Er ersetzt den Stand in dieser App. " +
                "Änderungen, die du seitdem direkt am Pult gemacht hast, sind darin nicht enthalten.", "Laden")) return;
        byte[]? data = null;
        bool ok = await RunWithProgressAsync("Letzten Pult-Stand laden", "Das Pult muss dafür nicht im Lesemodus sein.",
            async (p, ct) =>
            {
                p.Report(("Übertrage Abbild zur App …", 0));
                data = await b.GetImageAsync(new Progress<double>(v => p.Report(("Übertrage Abbild zur App …", v))), ct);
            });
        if (!ok || data == null) return;
        try
        {
            var img = new Dc192Image(data);
            ReplaceImage(img);
            AdoptMidiChannel(img.MidiChannel);
            ShowInfo($"Geladen: {img.RecordedSceneCount} Szenen belegt, MIDI-Kanal {img.MidiChannel}.", InfoBarSeverity.Success, "Abbild aus der Bridge");
        }
        catch (Exception ex) { ShowInfo(ex.Message, InfoBarSeverity.Error); }
    }
}
