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
    /// <summary>Other controls showing a channel (switches, selections): called with the new value.</summary>
    private readonly Dictionary<int, List<Action<byte>>> _chUpdaters = new();
    private readonly List<(Device Dev, Border? Swatch, List<(Border Swatch, int[] Seg)> Segs)> _cards = new();
    private readonly List<FrameworkElement> _freeRows = new();
    private int _freeCols;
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
            var tb = new ToggleButton { Width = 60, Height = 52, Padding = new Thickness(6, 4, 6, 6), Tag = s };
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
        _chUpdaters.Clear();
        _cards.Clear();
        foreach (var col in DeviceColumns.Children.OfType<StackPanel>()) col.Children.Clear();
        _cardElements.Clear();
        var groupsDone = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in _devices.OrderBy(d => d.Address))
        {
            if (d.Group == null) { _cardElements.Add(BuildDeviceCard(d)); continue; }
            if (!groupsDone.Add(d.Group)) continue;
            var members = _devices.Where(x => string.Equals(x.Group, d.Group, StringComparison.OrdinalIgnoreCase)).OrderBy(x => x.Address).ToList();
            _cardElements.Add(members.Count == 1 ? BuildDeviceCard(d) : BuildGroupCard(d.Group, members));
        }
        DeviceEmpty.Visibility = _devices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AllColorButton.Visibility = _devices.Count(d => FixtureProfile.HasColor(d.Roles)) > 1 ? Visibility.Visible : Visibility.Collapsed;

        var free = FreeChannels();
        FreeHeader.Text = $"Kanäle ohne Gerät ({free.Count})";
        FreeExpander.Visibility = free.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        FreePanel.Children.Clear();
        _freeRows.Clear();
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
        if (_freeRows.Count == 0) BuildFreeChannels();
    }

    private void BuildFreeChannels()
    {
        var v = _img.GetScene(SceneIdx);
        foreach (var ch in FreeChannels()) _freeRows.Add(ChannelRow(ch, $"DMX {ch + 1}", null, null, v, 56));
        _freeCols = 0;
        LayoutFreeChannels();
    }

    /// <summary>Free channels in as many columns as fit (about 210 px each), DMX numbers running left to right.</summary>
    private void LayoutFreeChannels()
    {
        if (_freeRows.Count == 0) return;
        double avail = DeviceScroller.ActualWidth - 24 - 48;
        int cols = Math.Clamp((int)((avail + 24) / (210 + 24)), 1, 8);
        if (cols == _freeCols) return;
        _freeCols = cols;
        FreePanel.Children.Clear();
        FreePanel.ColumnDefinitions.Clear();
        FreePanel.RowDefinitions.Clear();
        for (int c = 0; c < cols; c++) FreePanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        int rows = (_freeRows.Count + cols - 1) / cols;
        for (int r = 0; r < rows; r++) FreePanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int i = 0; i < _freeRows.Count; i++)
        {
            Grid.SetRow(_freeRows[i], i / cols);
            Grid.SetColumn(_freeRows[i], i % cols);
            FreePanel.Children.Add(_freeRows[i]);
        }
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
        LayoutFreeChannels();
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

    private Border CardBorder(UIElement child) => new()
    {
        Child = child, Background = CardBrush, BorderBrush = StrokeBrush, BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(8), Padding = new Thickness(16, 12, 16, 12)
    };

    private FrameworkElement BuildDeviceCard(Device d) => CardBorder(BuildDeviceContent(d, false));

    /// <summary>
    /// One card for a group (e.g. a multibar): name, actions for all members, then each member (heads, shared speed control …)
    /// with its own controls.
    /// </summary>
    private FrameworkElement BuildGroupCard(string group, List<Device> members)
    {
        var panel = new StackPanel { Spacing = 12 };
        var head = new Grid { ColumnSpacing = 8 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titles = new StackPanel { Spacing = 2 };
        titles.Children.Add(new TextBlock { Text = group, Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"], FontSize = 18, TextTrimming = TextTrimming.CharacterEllipsis });
        int first = members.Min(m => m.Address), last = members.Max(m => m.LastAddress);
        titles.Children.Add(new TextBlock { Text = $"DMX {first}–{last} · Gruppe mit {members.Count} Geräten", FontSize = 12, Opacity = 0.6, TextTrimming = TextTrimming.CharacterEllipsis });
        head.Children.Add(titles);
        var menu = new MenuFlyout();
        var full = new MenuFlyoutItem { Text = "Ganze Gruppe voll an", Icon = new FontIcon { Glyph = "" } };
        full.Click += (_, _) => SetDevices(members, true);
        var off = new MenuFlyoutItem { Text = "Ganze Gruppe aus", Icon = new FontIcon { Glyph = "" } };
        off.Click += (_, _) => SetDevices(members, false);
        menu.Items.Add(full);
        menu.Items.Add(off);
        var more = new Button { Content = new FontIcon { Glyph = "", FontSize = 14 }, Padding = new Thickness(8), Flyout = menu, VerticalAlignment = VerticalAlignment.Top };
        ToolTipService.SetToolTip(more, "Mehr");
        Grid.SetColumn(more, 1);
        head.Children.Add(more);
        panel.Children.Add(head);

        var colored = members.Where(m => FixtureProfile.HasColor(m.Roles)).ToList();
        if (colored.Count > 1)
        {
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
            content.Children.Add(new FontIcon { Glyph = "", FontSize = 16 });
            content.Children.Add(new TextBlock { Text = $"Farbe für alle {colored.Count} Teile", VerticalAlignment = VerticalAlignment.Center });
            panel.Children.Add(new Button
            {
                Content = content, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(10, 6, 10, 6),
                Flyout = MakeColorFlyout(() => DeviceColor(colored[0], FixtureProfile.Segments(colored[0].Roles)[0]), col =>
                {
                    var v = _img.GetScene(SceneIdx);
                    foreach (var m in colored) FixtureProfile.ApplyColor(v, m.Base, m.Roles, col.R, col.G, col.B);
                    _img.SetScene(SceneIdx, v);
                    LoadScene();
                })
            });
        }

        // parts that are only one colour (e.g. RGB heads): a row of colour buttons instead of a section each
        var compact = members.Where(IsColorOnly).ToList();
        void addSection(Device m) => panel.Children.Add(new Border
        {
            Child = BuildDeviceContent(m, true), BorderBrush = StrokeBrush, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(0, 10, 0, 0)
        });
        // shared controls (speed, mode …) first
        foreach (var m in members.Where(m => !FixtureProfile.HasColor(m.Roles))) addSection(m);
        if (compact.Count > 0)
        {
            var wrap = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, ItemWidth = 104, ItemHeight = 44 };
            var inner = new StackPanel { Spacing = 2 };
            foreach (var m in compact)
            {
                var segs = FixtureProfile.Segments(m.Roles);
                var sw = new Border { Width = 20, Height = 20, CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), BorderBrush = StrokeBrush };
                var c = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                c.Children.Add(sw);
                c.Children.Add(new TextBlock { Text = m.ShortName, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 56 });
                var b = new Button
                {
                    Content = c, Width = 98, Height = 38, Padding = new Thickness(8, 4, 8, 4), HorizontalContentAlignment = HorizontalAlignment.Left,
                    Flyout = MakeColorFlyout(() => DeviceColor(m, segs[0]), col => ApplyDeviceColor(m, segs, col))
                };
                var bm = new MenuFlyout();
                var be = new MenuFlyoutItem { Text = "Gerät bearbeiten", Icon = new SymbolIcon(Symbol.Edit) };
                be.Click += (_, _) => EditDevice(m);
                bm.Items.Add(be);
                b.ContextFlyout = bm;
                ToolTipService.SetToolTip(b, $"{m.Name} ({m.ChannelText} · {m.TypeName})");
                wrap.Children.Add(b);
                _cards.Add((m, sw, new()));
            }
            var cblock = new StackPanel { Spacing = 12 };
            cblock.Children.Add(wrap);
            var exp = new Expander
            {
                Header = $"Einzelne Kanäle der Teile ({compact.Sum(m => m.Channels)})", HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, Content = inner
            };
            exp.Expanding += (_, _) =>
            {
                if (inner.Children.Count > 0) return;
                var v = _img.GetScene(SceneIdx);
                foreach (var m in compact)
                {
                    var roles = m.Roles;
                    for (int i = 0; i < m.Channels; i++)
                        if (m.Base + i < v.Length)
                            inner.Children.Add(ChannelRow(m.Base + i, $"{m.ShortName} {m.Label(i, roles[i])}", $"DMX {m.Address + i}",
                                FixtureProfile.IsColorRole(roles[i]) ? RoleBrush(roles[i]) : null, v, 130));
                }
            };
            cblock.Children.Add(exp);
            panel.Children.Add(members.Any(m => !FixtureProfile.HasColor(m.Roles))
                ? new Border { Child = cblock, BorderBrush = StrokeBrush, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(0, 10, 0, 0) }
                : cblock);
        }

        // parts with more than a colour (dimmer, strobe, several segments …), each with its own controls
        foreach (var m in members.Where(m => FixtureProfile.HasColor(m.Roles) && !compact.Contains(m))) addSection(m);
        return CardBorder(panel);
    }

    /// <summary>Only colour channels forming one colour (RGB, RGBW …): shown as a colour button in a group card.</summary>
    private static bool IsColorOnly(Device d)
    {
        var roles = d.Roles;
        return roles.Length > 0 && roles.All(FixtureProfile.IsColorRole) && FixtureProfile.Segments(roles).Length == 1;
    }

    private void SetDevices(IEnumerable<Device> list, bool on)
    {
        var v = _img.GetScene(SceneIdx);
        foreach (var d in list) d.SetAll(v, on);
        _img.SetScene(SceneIdx, v);
        LoadScene();
    }

    private StackPanel BuildDeviceContent(Device d, bool inGroup)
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
        titles.Children.Add(new TextBlock { Text = inGroup ? d.ShortName : d.Name, Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"], TextTrimming = TextTrimming.CharacterEllipsis });
        titles.Children.Add(new TextBlock { Text = $"{d.ChannelText} · {d.TypeName}", FontSize = 12, Opacity = 0.6, TextTrimming = TextTrimming.CharacterEllipsis });
        head.Children.Add(titles);
        var menu = new MenuFlyout();
        var edit = new MenuFlyoutItem { Text = "Gerät bearbeiten", Icon = new SymbolIcon(Symbol.Edit) };
        edit.Click += (_, _) => EditDevice(d);
        var full = new MenuFlyoutItem { Text = "Licht voll an", Icon = new FontIcon { Glyph = "" } };
        full.Click += (_, _) => SetDevice(d, true);
        var off = new MenuFlyoutItem { Text = "Alles aus", Icon = new FontIcon { Glyph = "" } };
        off.Click += (_, _) => SetDevice(d, false);
        ToolTipService.SetToolTip(full, "Farb-, Helligkeits- und unbenannte Kanäle auf 255. Strobe, Schalter und Auswahl bleiben, wie sie sind.");
        ToolTipService.SetToolTip(off, "Alle Kanäle auf 0, Schalter auf ihren Aus-Wert");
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

        // brightness, strobe, switches, selections and named controls, in channel order
        bool primary = segs.Length > 0;
        int rows = 0;
        for (int i = 0; i < roles.Length; i++)
        {
            int ch = d.Base + i;
            if (ch >= scene.Length) break;
            FrameworkElement? row = roles[i] switch
            {
                ChannelRole.Dimmer or ChannelRole.Strobe => ChannelRow(ch, d.Label(i, roles[i]), null, null, scene),
                ChannelRole.Switch => SwitchRow(ch, d.Label(i, roles[i]), d.Extra(i), scene),
                ChannelRole.Select => SelectRow(ch, d.Label(i, roles[i]), d.Extra(i), scene),
                ChannelRole.None when d.HasName(i) => ChannelRow(ch, d.Label(i, roles[i]), null, null, scene),
                _ => null
            };
            if (row == null) continue;
            panel.Children.Add(row);
            primary = true;
            rows++;
        }
        if (segs.Length == 0 && rows == d.Channels)
        {
            _cards.Add((d, null, new()));
            return panel; // every channel already has its own control
        }

        // single channels, folded away unless there is nothing else to control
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
                if (d.Base + i < v.Length)
                    inner.Children.Add(ChannelRow(d.Base + i, d.Label(i, roles[i]), $"DMX {d.Address + i}",
                        FixtureProfile.IsColorRole(roles[i]) ? RoleBrush(roles[i]) : null, v));
        }
        exp.Expanding += (_, _) => fill();
        if (!primary) fill();
        panel.Children.Add(exp);

        _cards.Add((d, swatch, segList));
        return panel;
    }

    /// <summary>Label, horizontal 0–255 slider and value for one DMX channel (0-based).</summary>
    private FrameworkElement ChannelRow(int ch, string label, string? detail, Brush? tint, byte[] scene, double labelWidth = 112)
    {
        var g = new Grid { ColumnSpacing = 10 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(labelWidth) });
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

    /// <summary>Label and a control (switch, selection) in the same layout as a slider row.</summary>
    private static Grid LabeledRow(string label, string detail, FrameworkElement control)
    {
        var g = new Grid { ColumnSpacing = 10 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(112) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var lab = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        lab.Children.Add(new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis });
        lab.Children.Add(new TextBlock { Text = detail, FontSize = 11, Opacity = 0.6 });
        g.Children.Add(lab);
        Grid.SetColumn(control, 1);
        g.Children.Add(control);
        return g;
    }

    private void AddUpdater(int ch, Action<byte> a)
    {
        if (!_chUpdaters.TryGetValue(ch, out var list)) _chUpdaters[ch] = list = new();
        list.Add(a);
    }

    /// <summary>On/off switch: writes the configured on or off value. Counts as on when the value is nearer to the on value.</summary>
    private FrameworkElement SwitchRow(int ch, string label, ChannelExtra? x, byte[] scene)
    {
        int on = x?.OnValue ?? 255, off = x?.OffValue ?? 0;
        bool isOn(byte v) => Math.Abs(v - on) < Math.Abs(v - off);
        var ts = new ToggleSwitch { OnContent = $"An ({on})", OffContent = $"Aus ({off})", IsOn = isOn(scene[ch]), MinWidth = 0 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ts, label);
        ts.Toggled += (_, _) => { if (!_updating) SetChannelValue(ch, (byte)(ts.IsOn ? on : off)); };
        AddUpdater(ch, v => ts.IsOn = isOn(v));
        return LabeledRow(label, $"DMX {ch + 1}", ts);
    }

    /// <summary>Selection of named fixed values; another value shows as "Wert n".</summary>
    private FrameworkElement SelectRow(int ch, string label, ChannelExtra? x, byte[] scene)
    {
        var opts = x?.Options ?? new List<ChannelOption>();
        var box = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var o in opts) box.Items.Add(string.IsNullOrWhiteSpace(o.Name) ? $"Wert {o.Value}" : $"{o.Name}  ({o.Value})");
        void show(byte v)
        {
            box.SelectedIndex = opts.FindIndex(o => o.Value == v);
            box.PlaceholderText = $"Wert {v}";
        }
        show(scene[ch]);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(box, label);
        box.SelectionChanged += (_, _) => { if (!_updating && box.SelectedIndex >= 0) SetChannelValue(ch, (byte)opts[box.SelectedIndex].Value); };
        AddUpdater(ch, show);
        return LabeledRow(label, $"DMX {ch + 1}", box);
    }

    private void Slider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_updating) return;
        SetChannelValue((int)((Slider)sender).Tag, (byte)Math.Round(e.NewValue), sender);
    }

    /// <summary>Writes one channel of the current scene and updates every control showing it.</summary>
    private void SetChannelValue(int ch, byte v, object? source = null)
    {
        bool wasRecorded = _img.IsRecorded(SceneIdx);
        _img.SetChannel(SceneIdx, ch, v);
        _updating = true;
        if (_chSliders.TryGetValue(ch, out var list))
            foreach (var (s, t) in list)
            {
                if (!ReferenceEquals(s, source)) s.Value = v;
                t.Text = v.ToString();
            }
        if (_chUpdaters.TryGetValue(ch, out var ups)) foreach (var a in ups) a(v);
        _updating = false;
        UpdateSwatches();
        if (!wasRecorded) UpdateSceneButtons(); else UpdateScenePreview(_scene, true);
    }

    private void LoadScene()
    {
        if (!_scenesBuilt) return;
        _updating = true;
        var v = _img.GetScene(SceneIdx);
        foreach (var (ch, list) in _chSliders)
            foreach (var (s, t) in list) { s.Value = v[ch]; t.Text = v[ch].ToString(); }
        foreach (var (ch, ups) in _chUpdaters)
            foreach (var a in ups) a(v[ch]);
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

    /// <summary>Number and colours of a scene on its button, so that it can be found without opening it.</summary>
    private void UpdateScenePreview(int s, bool recorded)
    {
        var body = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center };
        body.Children.Add(new TextBlock { Text = $"{s + 1}", HorizontalAlignment = HorizontalAlignment.Center });
        if (!recorded) body.Children.Add(new TextBlock { Text = "leer", FontSize = 10, Opacity = 0.7, HorizontalAlignment = HorizontalAlignment.Center });
        else
        {
            var scene = _img.GetScene(Dc192Image.SceneIndex(_bank, s));
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
            foreach (var d in _devices.Where(d => FixtureProfile.HasColor(d.Roles)).OrderBy(d => d.Address))
            {
                double dim = FixtureProfile.GetDimmer(scene, d.Base, d.Roles);
                foreach (var seg in FixtureProfile.Segments(d.Roles))
                {
                    if (row.Children.Count == 4) break;
                    var (r, g, b) = FixtureProfile.GetColor(scene, d.Base, d.Roles, seg);
                    row.Children.Add(new Border
                    {
                        Width = 10, Height = 10, CornerRadius = new CornerRadius(2), BorderThickness = new Thickness(1),
                        BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(120, 128, 128, 128)),
                        Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, (byte)(r * dim), (byte)(g * dim), (byte)(b * dim)))
                    });
                }
            }
            body.Children.Add(row);
        }
        _sceneButtons[s].Content = body;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_sceneButtons[s], $"Szene {s + 1}" + (recorded ? "" : ", leer"));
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

    private void SetDevice(Device d, bool on)
    {
        var v = _img.GetScene(SceneIdx);
        d.SetAll(v, on);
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
        var d = Device.New(_devices, _devices.LastOrDefault());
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
        DevType.Items.Add(CustomType);
        var blocks = new MenuFlyout();
        foreach (var b in FixtureProfile.Blocks)
        {
            var it = new MenuFlyoutItem { Text = b.Name };
            it.Click += (_, _) => AppendBlock(b);
            blocks.Items.Add(it);
        }
        DevAddBlock.Flyout = blocks;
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
        if (DeviceList.SelectedItem != null) DeviceList.ScrollIntoView(DeviceList.SelectedItem);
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
        t.Children.Add(new TextBlock { Text = (d.Group != null ? d.Group + " · " : "") + $"{d.ChannelText} · {d.TypeName} · {d.Channels} {(d.Channels == 1 ? "Kanal" : "Kanäle")}", FontSize = 12, Opacity = 0.6, TextTrimming = TextTrimming.CharacterEllipsis });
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
        DevGroup.Text = d.Group ?? "";
        DevType.SelectedItem = TypeItem(d);
        DevChannels.Value = d.Channels;
        DevAddress.Maximum = Dc192Image.Channels - d.Channels + 1;
        DevAddress.Value = d.Address;
        _devUpdating = false;
        BuildRoleRows(d);
        UpdateDevInfo(d);
    }

    private const string CustomType = "Eigene Belegung";
    private static string TypeItem(Device d) => FixtureProfile.Presets.Any(p => p.Name == d.TypeName) ? d.TypeName : CustomType;

    private void UpdateTypeBox(Device d)
    {
        _devUpdating = true;
        DevType.SelectedItem = TypeItem(d);
        _devUpdating = false;
    }

    private static NumberBox ValueBox(string header, int value) => new()
    {
        Header = header, Minimum = 0, Maximum = 255, Value = value, Width = 130, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact
    };

    /// <summary>One block per channel: role, own name, and for switches/selections their DMX values.</summary>
    private void BuildRoleRows(Device d)
    {
        DevRoles.Children.Clear();
        var roles = d.Roles;
        for (int i = 0; i < d.Channels; i++)
        {
            int idx = i;
            var role = roles[i];
            var x = d.Extra(i);
            var block = new StackPanel { Spacing = 8, Padding = new Thickness(12, 8, 8, 10), CornerRadius = new CornerRadius(6), Background = CardBrush, BorderBrush = StrokeBrush, BorderThickness = new Thickness(1) };
            var g = new Grid { ColumnSpacing = 12 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var lab = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            lab.Children.Add(new TextBlock { Text = $"Kanal {i + 1}" });
            lab.Children.Add(new TextBlock { Text = $"DMX {d.Address + i}", FontSize = 11, Opacity = 0.6 });
            g.Children.Add(lab);

            var box = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Center };
            foreach (var r in FixtureProfile.AllRoles) box.Items.Add(FixtureProfile.RoleName(r));
            box.SelectedIndex = Array.IndexOf(FixtureProfile.AllRoles, role);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(box, $"Kanal {i + 1}");
            box.SelectionChanged += (_, _) =>
            {
                if (_devUpdating || box.SelectedIndex < 0) return;
                var rs = d.Roles;
                var nr = FixtureProfile.AllRoles[box.SelectedIndex];
                rs[idx] = nr;
                d.Code = FixtureProfile.Code(rs);
                var e = d.Extra(idx);
                if (nr == ChannelRole.Switch) { e = d.ExtraFor(idx); e.On ??= 255; e.Off ??= 0; }
                else if (e != null) { e.On = null; e.Off = null; }
                if (nr == ChannelRole.Select) { e = d.ExtraFor(idx); e.Options ??= new() { new() { Name = "Aus", Value = 0 }, new() { Name = "An", Value = 255 } }; }
                else if (e != null) e.Options = null;
                CleanExtras(d);
                UpdateTypeBox(d);
                DeviceChanged(d);
                BuildRoleRows(d);
            };
            Grid.SetColumn(box, 1);
            g.Children.Add(box);

            if (!FixtureProfile.IsColorRole(role))
            {
                var name = new TextBox
                {
                    Text = x?.Name ?? "", VerticalAlignment = VerticalAlignment.Center,
                    PlaceholderText = role switch
                    {
                        ChannelRole.None => "Name, z. B. Pan, Lüfter", ChannelRole.Switch => "Name, z. B. Nebel",
                        ChannelRole.Select => "Name, z. B. Programm", _ => "Eigener Name (optional)"
                    }
                };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(name, $"Name Kanal {i + 1}");
                name.TextChanged += (_, _) =>
                {
                    if (_devUpdating) return;
                    d.ExtraFor(idx).Name = string.IsNullOrWhiteSpace(name.Text) ? null : name.Text.Trim();
                    CleanExtras(d);
                    UpdateTypeBox(d);
                    DeviceChanged(d);
                };
                Grid.SetColumn(name, 2);
                g.Children.Add(name);
            }

            var del = new Button { Content = new FontIcon { Glyph = "\ue711", FontSize = 12 }, Padding = new Thickness(8), VerticalAlignment = VerticalAlignment.Center, IsEnabled = d.Channels > 1 };
            ToolTipService.SetToolTip(del, "Kanal entfernen (die folgenden rücken nach)");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(del, $"Kanal {i + 1} entfernen");
            del.Click += (_, _) =>
            {
                d.RemoveChannel(idx);
                ShowDeviceEditor(d);
                DeviceChanged(d);
            };
            Grid.SetColumn(del, 3);
            g.Children.Add(del);
            block.Children.Add(g);

            if (role == ChannelRole.Switch)
            {
                var e = d.ExtraFor(idx);
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Margin = new Thickness(84, 0, 0, 0) };
                var onBox = ValueBox("DMX-Wert bei An", e.OnValue);
                var offBox = ValueBox("DMX-Wert bei Aus", e.OffValue);
                onBox.ValueChanged += (_, a) => { if (!double.IsNaN(a.NewValue)) { e.On = (int)a.NewValue; DeviceChanged(d); } };
                offBox.ValueChanged += (_, a) => { if (!double.IsNaN(a.NewValue)) { e.Off = (int)a.NewValue; DeviceChanged(d); } };
                row.Children.Add(onBox);
                row.Children.Add(offBox);
                block.Children.Add(row);
            }
            else if (role == ChannelRole.Select)
            {
                var e = d.ExtraFor(idx);
                e.Options ??= new();
                var list = new StackPanel { Spacing = 6, Margin = new Thickness(84, 0, 0, 0) };
                list.Children.Add(new TextBlock { Text = "Feste Werte (Name und DMX-Wert, z. B. aus dem Handbuch)", FontSize = 12, Opacity = 0.7 });
                for (int k = 0; k < e.Options.Count; k++)
                {
                    var o = e.Options[k];
                    var og = new Grid { ColumnSpacing = 8 };
                    og.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    og.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    og.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    var on = new TextBox { Text = o.Name, PlaceholderText = "Name" };
                    on.TextChanged += (_, _) => { o.Name = on.Text; DeviceChanged(d); };
                    og.Children.Add(on);
                    var ov = new NumberBox { Minimum = 0, Maximum = 255, Value = o.Value, Width = 110, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
                    ov.ValueChanged += (_, a) => { if (!double.IsNaN(a.NewValue)) { o.Value = (int)a.NewValue; DeviceChanged(d); } };
                    Grid.SetColumn(ov, 1);
                    og.Children.Add(ov);
                    var od = new Button { Content = new FontIcon { Glyph = "\ue711", FontSize = 11 }, Padding = new Thickness(7) };
                    ToolTipService.SetToolTip(od, "Wert entfernen");
                    od.Click += (_, _) => { e.Options.Remove(o); DeviceChanged(d); BuildRoleRows(d); };
                    Grid.SetColumn(od, 2);
                    og.Children.Add(od);
                    list.Children.Add(og);
                }
                var add = new Button { Content = "Wert hinzufügen" };
                add.Click += (_, _) =>
                {
                    int next = e.Options.Count == 0 ? 0 : Math.Min(255, e.Options.Max(o => o.Value) + 1);
                    e.Options.Add(new ChannelOption { Name = "", Value = next });
                    DeviceChanged(d);
                    BuildRoleRows(d);
                };
                list.Children.Add(add);
                block.Children.Add(list);
            }
            DevRoles.Children.Add(block);
        }
    }

    /// <summary>Drops extras that no longer hold anything.</summary>
    private static void CleanExtras(Device d)
        => d.Extras.RemoveAll(e => string.IsNullOrWhiteSpace(e.Name) && e.On == null && e.Off == null && e.Options == null);

    private void AppendBlock(Block b)
    {
        var d = _editDev;
        if (d == null) return;
        if (!d.Append(b)) { ShowInfo($"Ein Gerät kann höchstens {Device.MaxChannels} Kanäle haben.", InfoBarSeverity.Warning); return; }
        ShowDeviceEditor(d);
        DeviceChanged(d);
    }

    private void UpdateDevInfo(Device d)
    {
        DevRangeText.Text = $"Belegt {d.ChannelText} ({d.TypeName}). Die Startadresse ist die, die am Gerät eingestellt ist.";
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

    private void DevGroup_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
        {
            var t = sender.Text.Trim();
            sender.ItemsSource = Device.Groups(_devices).Where(g => t.Length == 0 || g.Contains(t, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        if (_devUpdating || _editDev == null || args.Reason == AutoSuggestionBoxTextChangeReason.ProgrammaticChange && sender.Text == (_editDev.Group ?? "")) return;
        _editDev.Group = sender.Text;
        DeviceChanged(_editDev);
    }

    private void DevGroup_GotFocus(object sender, RoutedEventArgs e)
    {
        var groups = Device.Groups(_devices);
        DevGroup.ItemsSource = groups;
        if (groups.Count > 0 && DevGroup.Text.Length == 0) DevGroup.IsSuggestionListOpen = true;
    }

    /// <summary>Assistant for a device made of several parts (multibar): parts as single devices plus shared channels, in one group.</summary>
    private async void DevAddGroup_Click(object sender, RoutedEventArgs e)
    {
        var name = new TextBox { Header = "Name der Gruppe", Text = "Multibar" };
        var used = Device.Groups(_devices);
        if (used.Any(g => g.Equals("Multibar", StringComparison.OrdinalIgnoreCase)))
        {
            int n = 2;
            while (used.Any(g => g.Equals($"Multibar {n}", StringComparison.OrdinalIgnoreCase))) n++;
            name.Text = $"Multibar {n}";
        }
        var parts = new NumberBox { Header = "Anzahl Teile (Köpfe, Segmente)", Value = 4, Minimum = 1, Maximum = 24, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline, Width = 220, HorizontalAlignment = HorizontalAlignment.Left };
        var type = new ComboBox { Header = "Typ je Teil", MinWidth = 280 };
        foreach (var p in FixtureProfile.Presets.Where(p => p.Code.Length > 0)) type.Items.Add(p.Name);
        type.SelectedItem = "RGB";
        var shared = new NumberBox { Header = "Gemeinsame Kanäle (Speed, Modus …)", Value = 1, Minimum = 0, Maximum = 16, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline, Width = 220, HorizontalAlignment = HorizontalAlignment.Left };
        var pos = new RadioButtons { Header = "Gemeinsame Kanäle liegen", SelectedIndex = 0 };
        pos.Items.Add("vor den Teilen (zuerst)");
        pos.Items.Add("hinter den Teilen");
        var summary = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.8, FontSize = 12 };
        List<Device> preview() => Device.CreateGroup(_devices, name.Text, double.IsNaN(parts.Value) ? 1 : (int)parts.Value,
            FixtureProfile.Presets.First(p => p.Name == (type.SelectedItem as string ?? "RGB")), double.IsNaN(shared.Value) ? 0 : (int)shared.Value, pos.SelectedIndex == 0);
        void update()
        {
            var l = preview();
            int ch = l.Sum(d => d.Channels);
            summary.Text = $"Legt {l.Count} Geräte mit zusammen {ch} Kanälen an, ab DMX {l[0].Address}: " + string.Join(", ", l.Select(d => $"{d.ShortName} ({d.ChannelText})")) +
                ". Danach kannst du jedes Gerät einzeln anpassen, z. B. die Kanäle der Steuerung benennen oder die Startadresse ändern.";
        }
        name.TextChanged += (_, _) => update();
        parts.ValueChanged += (_, _) => update();
        shared.ValueChanged += (_, _) => update();
        type.SelectionChanged += (_, _) => update();
        pos.SelectionChanged += (_, _) => update();
        update();
        var body = new StackPanel { Spacing = 12, MinWidth = 380 };
        body.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Text = "Für Geräte mit einem DMX-Anschluss, aber mehreren Teilen, z. B. eine Multibar mit 4 Scheinwerfern und einem gemeinsamen Speed-Regler. Jedes Teil wird ein eigenes Gerät mit eigener Farbe, die gemeinsamen Kanäle kommen in ein Gerät „Steuerung“. In den Szenen stehen alle zusammen in einer Karte." });
        body.Children.Add(name);
        body.Children.Add(parts);
        body.Children.Add(type);
        body.Children.Add(shared);
        body.Children.Add(pos);
        body.Children.Add(summary);
        var dlg = new ContentDialog
        {
            Title = "Mehrteiliges Gerät anlegen", Content = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            PrimaryButtonText = "Anlegen", CloseButtonText = "Abbrechen", DefaultButton = ContentDialogButton.Primary, XamlRoot = Content.XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        var list = preview();
        _devices.AddRange(list);
        SaveDevices();
        RefreshDeviceList(list.FirstOrDefault(d => d.Name.EndsWith("Steuerung")) ?? list[0]);
        var over = list.Where(d => _devices.Any(d.Overlaps)).ToList();
        ShowInfo($"Gruppe „{list[0].Group}“ mit {list.Count} Geräten angelegt (DMX {list.Min(d => d.Address)}–{list.Max(d => d.LastAddress)})." +
            (over.Count > 0 ? " Achtung: Sie überschneidet sich mit anderen Geräten, bitte Startadressen prüfen." : ""), over.Count > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success);
    }

    private void DevType_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_devUpdating || _editDev == null) return;
        var preset = FixtureProfile.Presets.FirstOrDefault(p => p.Name == DevType.SelectedItem as string);
        if (preset == null) return; // "Eigene Belegung": edit the channel list below
        _editDev.ApplyPreset(preset);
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
        var d = Device.New(_devices, _editDev ?? _devices.LastOrDefault());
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
        ShowInfo($"{_devices.Count} Geräte exportiert: {f.Path}. Auf dem iPad unter „Geräte“ → „Geräteliste importieren“ öffnen.", InfoBarSeverity.Success);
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
