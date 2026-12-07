using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Dc192Control.Core;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;

namespace Dc192Control;

/// <summary>Devices (name, DMX address, channel layout): scene cards and the "Geräte" page.</summary>
public sealed partial class MainWindow
{
    private List<Device> _devices = new();
    /// <summary>All sliders currently shown per DMX channel (0-based); a channel can appear more than once.</summary>
    private readonly Dictionary<int, List<(Slider Slider, TextBlock Value)>> _chSliders = new();
    private readonly List<(Device Dev, Border? Swatch, List<(Border Swatch, int[] Seg)> Segs)> _cards = new();
    private readonly List<FrameworkElement> _cardElements = new();
    private int _cardCols;
    private bool _cardsDirty, _scenesBuilt;
    private Device? _editDev;
    private bool _devUpdating;
    private readonly Border[] _mapCells = new Border[Dc192Image.Channels];

    private Brush CardBrush => (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"];
    private Brush StrokeBrush => (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"];

    private void SaveDevices()
    {
        _settings.Devices = _devices;
        _settings.Save();
        _cardsDirty = true;
    }

    /// <summary>Distinct colour per device (same idea as on the iPad).</summary>
    private static Windows.UI.Color DeviceTint(int index)
    {
        double h = index * 7 % 12 / 12.0 * 6, s = 0.55, v = 0.9;
        int i = (int)Math.Floor(h) % 6;
        double f = h - Math.Floor(h), p = v * (1 - s), q = v * (1 - s * f), t = v * (1 - s * (1 - f));
        var (r, g, b) = i switch { 0 => (v, t, p), 1 => (q, v, p), 2 => (p, v, t), 3 => (p, q, v), 4 => (t, p, v), _ => (v, p, q) };
        return Windows.UI.Color.FromArgb(255, (byte)(r * 255), (byte)(g * 255), (byte)(b * 255));
    }

    // ===================== scenes page =====================
    private void BuildScenesPage()
    {
        for (int b = 1; b <= Dc192Image.Banks; b++) BankBox.Items.Add($"Bank {b}");
        BankBox.SelectedIndex = 0;
        for (int s = 0; s < Dc192Image.ScenesPerBank; s++)
        {
            var tb = new ToggleButton { Content = $"{s + 1}", Width = 52, Height = 40, Tag = s };
            tb.Click += (o, _) => { _scene = (int)((ToggleButton)o).Tag; LoadScene(); };
            _sceneButtons[s] = tb;
            SceneButtons.Children.Add(tb);
        }
        AllColorButton.Flyout = MakeColorFlyout(
            () => _devices.Where(d => FixtureProfile.HasColor(d.Roles)).Select(d => DeviceColor(d, FixtureProfile.Segments(d.Roles)[0])).FirstOrDefault(Colors.White),
            col =>
            {
                var v = _img.GetScene(SceneIdx);
                foreach (var d in _devices.Where(d => FixtureProfile.HasColor(d.Roles))) FixtureProfile.ApplyColor(v, d.Base, d.Roles, col.R, col.G, col.B);
                _img.SetScene(SceneIdx, v);
                LoadScene();
            });
        DeviceScroller.SizeChanged += (_, _) => LayoutCards();
        ScenesPage.SizeChanged += (_, e) => LayoutSceneHeader(e.NewSize.Width);
        _scenesBuilt = true;
        RebuildDeviceCards();
    }

    private void RebuildDeviceCards()
    {
        _cardsDirty = false;
        _chSliders.Clear();
        _cards.Clear();
        foreach (var col in DeviceColumns.Children.OfType<StackPanel>()) col.Children.Clear();
        _cardElements.Clear();
        foreach (var d in _devices.OrderBy(d => d.Address)) _cardElements.Add(BuildDeviceCard(d));
        DeviceEmpty.Visibility = _devices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AllColorButton.Visibility = _devices.Count(d => FixtureProfile.HasColor(d.Roles)) > 1 ? Visibility.Visible : Visibility.Collapsed;

        var free = FreeChannels();
        FreeHeader.Text = $"Kanäle ohne Gerät ({free.Count})";
        FreeExpander.Visibility = free.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        FreePanel.Children.Clear();
        if (FreeExpander.IsExpanded) BuildFreeChannels();

        _cardCols = 0;
        LayoutCards();
        LoadScene();
    }

    private List<int> FreeChannels()
    {
        var used = new HashSet<int>(_devices.SelectMany(d => Enumerable.Range(d.Base, d.Channels)));
        return Enumerable.Range(0, Dc192Image.Channels).Where(c => !used.Contains(c)).ToList();
    }

    private void FreeExpander_Expanding(Expander sender, ExpanderExpandingEventArgs args)
    {
        if (FreePanel.Children.Count == 0) BuildFreeChannels();
    }

    private void BuildFreeChannels()
    {
        var v = _img.GetScene(SceneIdx);
        foreach (var ch in FreeChannels()) FreePanel.Children.Add(ChannelRow(ch, $"DMX {ch + 1}", null, null, v));
    }

    /// <summary>Bank, scene buttons and actions in one row when wide, wrapped onto two or three rows when narrow.</summary>
    private void LayoutSceneHeader(double width)
    {
        double inner = width - 48;
        int mode = inner >= 1140 ? 0 : inner >= 620 ? 1 : 2;
        Grid.SetRow(ScenePicker, mode == 2 ? 1 : 0);
        Grid.SetColumn(ScenePicker, mode == 2 ? 0 : 1);
        Grid.SetColumnSpan(ScenePicker, mode == 2 ? 3 : 1);
        Grid.SetRow(SceneActions, mode == 0 ? 0 : mode == 1 ? 1 : 2);
        Grid.SetColumn(SceneActions, mode == 0 ? 2 : 0);
        Grid.SetColumnSpan(SceneActions, mode == 0 ? 1 : 3);
        SceneActions.HorizontalAlignment = mode == 0 ? HorizontalAlignment.Right : HorizontalAlignment.Left;
    }

    /// <summary>Distributes the cards over as many columns as fit (at least 360 px each).</summary>
    private void LayoutCards()
    {
        double avail = DeviceScroller.ActualWidth - 24;
        if (avail <= 0) return;
        int cols = Math.Max(1, (int)((avail + 16) / (360 + 16)));
        if (cols == _cardCols) return;
        _cardCols = cols;
        foreach (var c in DeviceColumns.Children.OfType<StackPanel>()) c.Children.Clear();
        DeviceColumns.Children.Clear();
        DeviceColumns.ColumnDefinitions.Clear();
        for (int i = 0; i < cols; i++)
        {
            DeviceColumns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var sp = new StackPanel { Spacing = 16 };
            Grid.SetColumn(sp, i);
            DeviceColumns.Children.Add(sp);
        }
        var panels = DeviceColumns.Children.OfType<StackPanel>().ToArray();
        for (int i = 0; i < _cardElements.Count; i++) panels[i % cols].Children.Add(_cardElements[i]);
    }

    private FrameworkElement BuildDeviceCard(Device d)
    {
        var roles = d.Roles;
        var segs = FixtureProfile.Segments(roles);
        var scene = _img.GetScene(SceneIdx);
        var panel = new StackPanel { Spacing = 12 };

        // header: name, address, menu
        var head = new Grid { ColumnSpacing = 8 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titles = new StackPanel { Spacing = 2 };
        titles.Children.Add(new TextBlock { Text = d.Name, Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"], TextTrimming = TextTrimming.CharacterEllipsis });
        titles.Children.Add(new TextBlock { Text = $"{d.ChannelText} · {d.TypeName}", FontSize = 12, Opacity = 0.6, TextTrimming = TextTrimming.CharacterEllipsis });
        head.Children.Add(titles);
        var menu = new MenuFlyout();
        var edit = new MenuFlyoutItem { Text = "Gerät bearbeiten", Icon = new SymbolIcon(Symbol.Edit) };
        edit.Click += (_, _) => EditDevice(d);
        var full = new MenuFlyoutItem { Text = "Alle Kanäle voll", Icon = new FontIcon { Glyph = "" } };
        full.Click += (_, _) => SetDevice(d, 255);
        var off = new MenuFlyoutItem { Text = "Alle Kanäle aus", Icon = new FontIcon { Glyph = "" } };
        off.Click += (_, _) => SetDevice(d, 0);
        menu.Items.Add(edit);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(full);
        menu.Items.Add(off);
        var more = new Button { Content = new FontIcon { Glyph = "", FontSize = 14 }, Padding = new Thickness(8), Flyout = menu, VerticalAlignment = VerticalAlignment.Top };
        ToolTipService.SetToolTip(more, "Mehr");
        Grid.SetColumn(more, 1);
        head.Children.Add(more);
        panel.Children.Add(head);

        // colour
        Border? swatch = null;
        var segList = new List<(Border, int[])>();
        if (segs.Length > 0)
        {
            swatch = new Border { Width = 22, Height = 22, CornerRadius = new CornerRadius(11), BorderThickness = new Thickness(1), BorderBrush = StrokeBrush };
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            content.Children.Add(swatch);
            content.Children.Add(new TextBlock { Text = segs.Length > 1 ? $"Farbe für alle {segs.Length} Segmente" : "Farbe", VerticalAlignment = VerticalAlignment.Center });
            var btn = new Button
            {
                Content = content, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(10, 6, 10, 6),
                Flyout = MakeColorFlyout(() => DeviceColor(d, segs[0]), col => ApplyDeviceColor(d, segs, col))
            };
            panel.Children.Add(btn);
            if (segs.Length > 1)
            {
                var wrap = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, ItemWidth = 46, ItemHeight = 36 };
                for (int i = 0; i < segs.Length; i++)
                {
                    var seg = segs[i];
                    var sw = new Border { CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1), BorderBrush = StrokeBrush, Height = 18, Width = 28 };
                    var sb = new Button
                    {
                        Content = sw, Padding = new Thickness(4), Width = 40, Height = 30,
                        Flyout = MakeColorFlyout(() => DeviceColor(d, seg), col => ApplyDeviceColor(d, new[] { seg }, col))
                    };
                    ToolTipService.SetToolTip(sb, $"Segment {i + 1} (DMX {d.Address + seg.Min()}–{d.Address + seg.Max()})");
                    wrap.Children.Add(sb);
                    segList.Add((sw, seg));
                }
                panel.Children.Add(wrap);
            }
        }

        // brightness / strobe
        for (int i = 0; i < roles.Length; i++)
            if (roles[i] is ChannelRole.Dimmer or ChannelRole.Strobe)
                panel.Children.Add(ChannelRow(d.Base + i, FixtureProfile.RoleName(roles[i]), null, null, scene));

        // single channels, folded away unless there is nothing else to control
        bool primary = segs.Length > 0 || roles.Contains(ChannelRole.Dimmer) || roles.Contains(ChannelRole.Strobe);
        var inner = new StackPanel { Spacing = 2 };
        var exp = new Expander
        {
            Header = $"Einzelne Kanäle ({d.Channels})", HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = inner, IsExpanded = !primary
        };
        void fill()
        {
            if (inner.Children.Count > 0) return;
            var v = _img.GetScene(SceneIdx);
            for (int i = 0; i < d.Channels; i++)
                inner.Children.Add(ChannelRow(d.Base + i, roles[i] == ChannelRole.None ? $"Kanal {i + 1}" : FixtureProfile.RoleName(roles[i]),
                    $"DMX {d.Address + i}", roles[i] is ChannelRole.None or ChannelRole.Dimmer or ChannelRole.Strobe ? null : RoleBrush(roles[i]), v));
        }
        exp.Expanding += (_, _) => fill();
        if (!primary) fill();
        panel.Children.Add(exp);

        _cards.Add((d, swatch, segList));
        return new Border
        {
            Child = panel, Background = CardBrush, BorderBrush = StrokeBrush, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(16, 12, 16, 12)
        };
    }

    /// <summary>Label, horizontal 0–255 slider and value for one DMX channel (0-based).</summary>
    private FrameworkElement ChannelRow(int ch, string label, string? detail, Brush? tint, byte[] scene)
    {
        var g = new Grid { ColumnSpacing = 10 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
        var lab = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        lab.Children.Add(new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis });
        if (detail != null) lab.Children.Add(new TextBlock { Text = detail, FontSize = 11, Opacity = 0.6 });
        g.Children.Add(lab);
        var sl = new Slider { Minimum = 0, Maximum = 255, StepFrequency = 1, Tag = ch, Value = scene[ch], VerticalAlignment = VerticalAlignment.Center, IsThumbToolTipEnabled = true };
        if (tint != null) sl.Foreground = tint; // the slider template fills the value part with Foreground
        ToolTipService.SetToolTip(sl, $"{label} (DMX {ch + 1})");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(sl, label);
        sl.ValueChanged += Slider_ValueChanged;
        Grid.SetColumn(sl, 1);
        g.Children.Add(sl);
        var val = new TextBlock { Text = scene[ch].ToString(), FontFamily = new FontFamily("Consolas"), Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        Grid.SetColumn(val, 2);
        g.Children.Add(val);
        if (!_chSliders.TryGetValue(ch, out var list)) _chSliders[ch] = list = new();
        list.Add((sl, val));
        return g;
    }

    private void Slider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_updating) return;
        int ch = (int)((Slider)sender).Tag;
        byte v = (byte)Math.Round(e.NewValue);
        bool wasRecorded = _img.IsRecorded(SceneIdx);
        _img.SetChannel(SceneIdx, ch, v);
        _updating = true;
        foreach (var (s, t) in _chSliders[ch])
        {
            if (s != sender) s.Value = v;
            t.Text = v.ToString();
        }
        _updating = false;
        UpdateSwatches();
        if (!wasRecorded) UpdateSceneButtons();
    }

    private void LoadScene()
    {
        if (!_scenesBuilt) return;
        _updating = true;
        var v = _img.GetScene(SceneIdx);
        foreach (var (ch, list) in _chSliders)
            foreach (var (s, t) in list) { s.Value = v[ch]; t.Text = v[ch].ToString(); }
        _updating = false;
        UpdateSwatches();
        UpdateSceneButtons();
    }

    private void UpdateSwatches()
    {
        var scene = _img.GetScene(SceneIdx);
        foreach (var (d, swatch, segs) in _cards)
        {
            var roles = d.Roles;
            double dim = FixtureProfile.GetDimmer(scene, d.Base, roles);
            SolidColorBrush Brush((byte r, byte g, byte b) c) => new(Windows.UI.Color.FromArgb(255, (byte)(c.r * dim), (byte)(c.g * dim), (byte)(c.b * dim)));
            if (swatch != null) swatch.Background = Brush(FixtureProfile.GetColor(scene, d.Base, roles));
            foreach (var (sw, seg) in segs) sw.Background = Brush(FixtureProfile.GetColor(scene, d.Base, roles, seg));
        }
    }

    private Windows.UI.Color DeviceColor(Device d, int[] seg)
    {
        var (r, g, b) = FixtureProfile.GetColor(_img.GetScene(SceneIdx), d.Base, d.Roles, seg);
        return Windows.UI.Color.FromArgb(255, r, g, b);
    }

    private void ApplyDeviceColor(Device d, int[][] segs, Windows.UI.Color col)
    {
        var v = _img.GetScene(SceneIdx);
        FixtureProfile.ApplyColor(v, d.Base, d.Roles, segs, col.R, col.G, col.B);
        _img.SetScene(SceneIdx, v);
        LoadScene();
    }

    private void SetDevice(Device d, byte value)
    {
        var v = _img.GetScene(SceneIdx);
        for (int c = d.Base; c < Math.Min(d.Base + d.Channels, v.Length); c++) v[c] = value;
        _img.SetScene(SceneIdx, v);
        LoadScene();
    }

    private void EditDevice(Device d)
    {
        _editDev = d;
        Nav.SelectedItem = Nav.MenuItems.OfType<NavigationViewItem>().First(i => (string)i.Tag == "devices");
    }

    private void DevAddFromScenes_Click(object sender, RoutedEventArgs e)
    {
        var d = Device.New(_devices);
        _devices.Add(d);
        SaveDevices();
        EditDevice(d);
        DevName.Focus(FocusState.Programmatic);
        DevName.SelectAll();
    }

    // ===================== devices page =====================
    private void BuildDevicesPage()
    {
        foreach (var p in FixtureProfile.Presets) DevType.Items.Add(p.Name);
        DevType.Items.Add("Eigene Belegung");
        for (int row = 0; row < Dc192Image.Fixtures; row++)
        {
            ChannelMapGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var lbl = new TextBlock { Text = $"{row + 1}", FontSize = 11, Opacity = 0.6, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetRow(lbl, row);
            ChannelMapGrid.Children.Add(lbl);
            for (int col = 0; col < 16; col++)
            {
                var cell = new Border { Height = 12, CornerRadius = new CornerRadius(2) };
                Grid.SetRow(cell, row);
                Grid.SetColumn(cell, col + 1);
                ChannelMapGrid.Children.Add(cell);
                _mapCells[row * 16 + col] = cell;
            }
        }
        ChannelMapGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
        DevicesPage.SizeChanged += (_, e) =>
        {
            bool narrow = e.NewSize.Width < 900;
            DeviceListColumn.Width = new GridLength(narrow ? 250 : 380);
            ChannelMapCard.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        };
        for (int col = 0; col < 16; col++) ChannelMapGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        RefreshDeviceList(_devices.FirstOrDefault());
    }

    private void RefreshDeviceList(Device? select)
    {
        _devUpdating = true;
        DeviceList.Items.Clear();
        for (int i = 0; i < _devices.Count; i++) DeviceList.Items.Add(DeviceListItem(_devices[i], i));
        if (select != null && !_devices.Contains(select)) select = null;
        select ??= _devices.FirstOrDefault();
        DeviceList.SelectedIndex = select == null ? -1 : _devices.IndexOf(select);
        _devUpdating = false;
        ShowDeviceEditor(select);
        UpdateChannelMap();
    }

    private FrameworkElement DeviceListItem(Device d, int index)
    {
        var g = new Grid { ColumnSpacing = 12, Padding = new Thickness(0, 6, 0, 6) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.Children.Add(new Border { Width = 12, Height = 12, CornerRadius = new CornerRadius(6), Background = new SolidColorBrush(DeviceTint(index)), VerticalAlignment = VerticalAlignment.Center });
        var t = new StackPanel();
        t.Children.Add(new TextBlock { Text = string.IsNullOrWhiteSpace(d.Name) ? "(ohne Namen)" : d.Name, TextTrimming = TextTrimming.CharacterEllipsis });
        t.Children.Add(new TextBlock { Text = $"{d.ChannelText} · {d.TypeName} · {d.Channels} {(d.Channels == 1 ? "Kanal" : "Kanäle")}", FontSize = 12, Opacity = 0.6, TextTrimming = TextTrimming.CharacterEllipsis });
        Grid.SetColumn(t, 1);
        g.Children.Add(t);
        var o = _devices.FirstOrDefault(d.Overlaps);
        if (o != null)
        {
            var warn = new FontIcon { Glyph = "", Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 252, 185, 0)), FontSize = 16 };
            ToolTipService.SetToolTip(warn, $"Überschneidet sich mit {o.Name}");
            Grid.SetColumn(warn, 2);
            g.Children.Add(warn);
        }
        return g;
    }

    private void UpdateDeviceListItems()
    {
        _devUpdating = true;
        int sel = DeviceList.SelectedIndex;
        for (int i = 0; i < _devices.Count && i < DeviceList.Items.Count; i++)
        {
            var c = (Grid)DeviceList.Items[i];
            var fresh = (Grid)DeviceListItem(_devices[i], i);
            c.Children.Clear();
            foreach (var ch in fresh.Children.ToList()) { fresh.Children.Remove(ch); c.Children.Add(ch); }
        }
        DeviceList.SelectedIndex = sel;
        _devUpdating = false;
    }

    private void UpdateChannelMap()
    {
        var empty = new SolidColorBrush(Windows.UI.Color.FromArgb(40, 128, 128, 128));
        var owner = new int[Dc192Image.Channels];
        Array.Fill(owner, -1);
        for (int i = 0; i < _devices.Count; i++)
            for (int c = _devices[i].Base; c < Math.Min(_devices[i].Base + _devices[i].Channels, owner.Length); c++) owner[c] = i;
        for (int c = 0; c < owner.Length; c++)
        {
            _mapCells[c].Background = owner[c] < 0 ? empty : new SolidColorBrush(DeviceTint(owner[c]));
            ToolTipService.SetToolTip(_mapCells[c], $"DMX {c + 1}" + (owner[c] < 0 ? " – frei" : $" – {_devices[owner[c]].Name}"));
        }
    }

    private void DeviceList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_devUpdating) return;
        int i = DeviceList.SelectedIndex;
        ShowDeviceEditor(i >= 0 && i < _devices.Count ? _devices[i] : null);
    }

    private void ShowDeviceEditor(Device? d)
    {
        _editDev = d;
        DevDeleteButton.IsEnabled = d != null;
        DeviceEditor.Visibility = d == null ? Visibility.Collapsed : Visibility.Visible;
        DevNone.Visibility = d == null ? Visibility.Visible : Visibility.Collapsed;
        if (d == null) return;
        _devUpdating = true;
        DevName.Text = d.Name;
        DevType.SelectedItem = d.TypeName;
        DevChannels.Value = d.Channels;
        DevAddress.Maximum = Dc192Image.Channels - d.Channels + 1;
        DevAddress.Value = d.Address;
        _devUpdating = false;
        BuildRoleRows(d);
        UpdateDevInfo(d);
    }

    private void BuildRoleRows(Device d)
    {
        DevRoles.Children.Clear();
        var roles = d.Roles;
        for (int i = 0; i < d.Channels; i++)
        {
            int idx = i;
            var g = new Grid { ColumnSpacing = 12 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var lab = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            lab.Children.Add(new TextBlock { Text = $"Kanal {i + 1}" });
            lab.Children.Add(new TextBlock { Text = $"DMX {d.Address + i}", FontSize = 11, Opacity = 0.6 });
            g.Children.Add(lab);
            var box = new ComboBox { Width = 200 };
            foreach (var r in FixtureProfile.AllRoles) box.Items.Add(FixtureProfile.RoleName(r));
            box.SelectedIndex = Array.IndexOf(FixtureProfile.AllRoles, roles[i]);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(box, $"Kanal {i + 1}");
            box.SelectionChanged += (_, _) =>
            {
                if (_devUpdating || box.SelectedIndex < 0) return;
                var rs = d.Roles;
                rs[idx] = FixtureProfile.AllRoles[box.SelectedIndex];
                d.Code = FixtureProfile.Code(rs);
                _devUpdating = true;
                DevType.SelectedItem = d.TypeName;
                _devUpdating = false;
                DeviceChanged(d);
            };
            Grid.SetColumn(box, 1);
            g.Children.Add(box);
            DevRoles.Children.Add(g);
        }
    }

    private void UpdateDevInfo(Device d)
    {
        DevRangeText.Text = $"Belegt {d.ChannelText}. Die Startadresse ist die, die am Gerät eingestellt ist.";
        var o = _devices.Where(d.Overlaps).Select(x => x.Name).ToList();
        DevOverlap.IsOpen = o.Count > 0;
        DevOverlap.Message = o.Count > 0 ? $"{d.ChannelText} überschneidet sich mit {string.Join(", ", o)}." : "";
    }

    private void DeviceChanged(Device d)
    {
        d.Clamp();
        SaveDevices();
        UpdateDevInfo(d);
        UpdateDeviceListItems();
        UpdateChannelMap();
    }

    private void DevName_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_devUpdating || _editDev == null) return;
        _editDev.Name = DevName.Text.Trim();
        DeviceChanged(_editDev);
    }

    private void DevType_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_devUpdating || _editDev == null) return;
        var preset = FixtureProfile.Presets.FirstOrDefault(p => p.Name == DevType.SelectedItem as string);
        if (preset.Name == null) return; // "Eigene Belegung": edit the channel list below
        _editDev.Code = preset.Code;
        if (preset.Code.Length > 0) _editDev.Channels = preset.Code.Length;
        _editDev.Clamp();
        ShowDeviceEditor(_editDev);
        DeviceChanged(_editDev);
    }

    private void DevChannels_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_devUpdating || _editDev == null || double.IsNaN(args.NewValue)) return;
        _editDev.Channels = (int)args.NewValue;
        _editDev.Clamp();
        ShowDeviceEditor(_editDev);
        DeviceChanged(_editDev);
    }

    private void DevAddress_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_devUpdating || _editDev == null || double.IsNaN(args.NewValue)) return;
        _editDev.Address = (int)args.NewValue;
        _editDev.Clamp();
        BuildRoleRows(_editDev);
        DeviceChanged(_editDev);
    }

    private void DevAdd_Click(object sender, RoutedEventArgs e)
    {
        var d = Device.New(_devices);
        _devices.Add(d);
        SaveDevices();
        RefreshDeviceList(d);
        DevName.Focus(FocusState.Programmatic);
        DevName.SelectAll();
    }

    private async void DevDelete_Click(object sender, RoutedEventArgs e)
    {
        var d = _editDev;
        if (d == null) return;
        if (!await ConfirmAsync($"„{d.Name}“ löschen?", "Das Gerät wird entfernt. Die Werte in den Szenen bleiben erhalten.", "Löschen")) return;
        int i = _devices.IndexOf(d);
        _devices.Remove(d);
        SaveDevices();
        RefreshDeviceList(_devices.Count == 0 ? null : _devices[Math.Min(i, _devices.Count - 1)]);
    }

    private async void DevExport_Click(object sender, RoutedEventArgs e)
    {
        if (_devices.Count == 0) { ShowInfo("Es gibt noch keine Geräte zum Exportieren.", InfoBarSeverity.Warning); return; }
        var p = new FileSavePicker { SuggestedFileName = "dc192-geraete" };
        WinRT.Interop.InitializeWithWindow.Initialize(p, Hwnd);
        p.FileTypeChoices.Add("DC-192-Geräteliste", new List<string> { ".json" });
        var f = await p.PickSaveFileAsync();
        if (f == null) return;
        await File.WriteAllTextAsync(f.Path, Device.Export(_devices));
        ShowInfo($"{_devices.Count} Geräte exportiert: {f.Path}. Auf dem iPad unter „Geräte“ → „Importieren“ öffnen.", InfoBarSeverity.Success);
    }

    private async void DevImport_Click(object sender, RoutedEventArgs e)
    {
        var p = new FileOpenPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(p, Hwnd);
        p.FileTypeFilter.Add(".json");
        var f = await p.PickSingleFileAsync();
        if (f == null) return;
        List<Device> list;
        try { list = Device.Import(await File.ReadAllTextAsync(f.Path)); }
        catch (Exception ex) { ShowInfo(ex.Message, InfoBarSeverity.Error, "Geräteliste nicht lesbar"); return; }

        bool replace = true;
        if (_devices.Count > 0)
        {
            var dlg = new ContentDialog
            {
                Title = $"{list.Count} Geräte importieren",
                Content = new TextBlock { Text = $"Die App hat schon {_devices.Count} Geräte. Ersetzen oder die importierten hinzufügen?", TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = "Ersetzen", SecondaryButtonText = "Hinzufügen", CloseButtonText = "Abbrechen",
                DefaultButton = ContentDialogButton.Primary, XamlRoot = Content.XamlRoot
            };
            var r = await dlg.ShowAsync();
            if (r == ContentDialogResult.None) return;
            replace = r == ContentDialogResult.Primary;
        }
        if (replace) _devices.Clear();
        foreach (var d in list)
        {
            if (_devices.Any(x => x.Id == d.Id)) d.Id = Guid.NewGuid();
            _devices.Add(d);
        }
        SaveDevices();
        RefreshDeviceList(list[0]);
        ShowInfo($"{list.Count} Geräte importiert.", InfoBarSeverity.Success);
    }
}
