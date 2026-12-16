using System;
using System.Collections.Generic;
using System.Linq;
using Dc192Control.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dc192Control;

/// <summary>Page "Pult-Einstellungen" and the console buttons that every page shows.</summary>
public sealed partial class MainWindow
{
    private sealed record AxisRow(int Fixture, JoystickAxis Axis, ComboBox Coarse, ComboBox Fine, CheckBox Reverse);

    private readonly List<AxisRow> _axisRows = new();
    private bool _settingsUpdating;

    /// <summary>Same commands on every page, so reading the console never needs a page change.</summary>
    private CommandBar MakeConsoleBar()
    {
        AppBarButton Make(string label, string glyph, RoutedEventHandler click)
        {
            var b = new AppBarButton { Label = label, Icon = new FontIcon { Glyph = glyph } };
            b.Click += click;
            return b;
        }
        var bar = new CommandBar
        {
            DefaultLabelPosition = CommandBarDefaultLabelPosition.Right,
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent),
            HorizontalAlignment = HorizontalAlignment.Right
        };
        bar.PrimaryCommands.Add(Make("Vom Pult lesen", "", ReadConsole_Click));
        bar.PrimaryCommands.Add(Make("An Pult senden", "", WriteConsole_Click));
        bar.SecondaryCommands.Add(Make("Letztes Abbild aus der Bridge laden", "", LoadBridgeImage_Click));
        bar.SecondaryCommands.Add(Make("Datei öffnen", "", Open_Click));
        bar.SecondaryCommands.Add(Make("Datei speichern", "", Save_Click));
        return bar;
    }

    private void BuildConsolePage()
    {
        foreach (var slot in new[] { ControlBarSlot, ChasesBarSlot, SettingsBarSlot, ConnectionBarSlot, HelpBarSlot })
            slot.Children.Add(MakeConsoleBar());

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
                ShowInfo("In der Bridge liegt noch kein Abbild. Lies zuerst das Pult.", InfoBarSeverity.Warning);
                return;
            }
        }
        catch (Exception ex) { ShowInfo(ex.Message, InfoBarSeverity.Error, "Bridge"); return; }
        if (!await ConfirmAsync("Letztes Abbild laden",
                "Die Bridge hebt das zuletzt gelesene oder gesendete Abbild auf. Es ersetzt den Stand in dieser App. " +
                "Änderungen, die du seitdem direkt am Pult gemacht hast, sind darin nicht enthalten.", "Laden")) return;
        byte[]? data = null;
        bool ok = await RunWithProgressAsync("Letztes Abbild laden", "Das Pult muss dafür nicht im Lesemodus sein.",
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
