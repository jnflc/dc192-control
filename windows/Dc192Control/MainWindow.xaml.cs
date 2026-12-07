using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dc192Control.Core;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;

namespace Dc192Control;

public sealed class AppSettings
{
    public int Mode { get; set; }
    public string Port { get; set; } = "";
    public string Host { get; set; } = "dc192.local";
    public ulong BleAddress { get; set; }
    public string BleName { get; set; } = "";
    public string MidiOut { get; set; } = "";
    public int MidiChannel { get; set; } = 1;
    /// <summary>Channel layout code per fixture slot (see FixtureProfile).</summary>
    public List<string> Profiles { get; set; } = new();

    public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DC192Control");
    private static string FilePath => Path.Combine(Dir, "settings.json");

    public static AppSettings Load()
    {
        try { return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new(); }
        catch { return new(); }
    }

    public void Save()
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this));
    }
}

public sealed partial class MainWindow : Window
{
    private const string BridgeMidiName = "Bridge (DIN-MIDI am ESP32)";
    private Dc192Image _img;
    private int _bank, _scene;
    private byte[]? _clip;
    private IBridge? _bridge;
    private readonly WinMidi _midi = new();
    private readonly AppSettings _settings = AppSettings.Load();
    private readonly Slider[] _sliders = new Slider[Dc192Image.Channels];
    private readonly TextBlock[] _values = new TextBlock[Dc192Image.Channels];
    private readonly ToggleButton[] _sceneButtons = new ToggleButton[Dc192Image.ScenesPerBank];
    private readonly ChannelRole[][] _roles = new ChannelRole[Dc192Image.Fixtures][];
    private readonly TextBlock[] _roleLabels = new TextBlock[Dc192Image.Channels];
    private readonly Border[] _swatches = new Border[Dc192Image.Fixtures];
    private readonly Button[] _colorButtons = new Button[Dc192Image.Fixtures];
    private readonly TextBlock[] _colorButtonTexts = new TextBlock[Dc192Image.Fixtures];
    private readonly Grid[] _fixtureGrids = new Grid[Dc192Image.Fixtures];
    private readonly List<(Button Button, Border Swatch, int[] Segment)>[] _segmentBars =
        Enumerable.Range(0, Dc192Image.Fixtures).Select(_ => new List<(Button, Border, int[])>()).ToArray();
    private bool _updating;
    private readonly DispatcherQueueTimer _autosave;
    private List<MidiPortInfo> _midiOuts = new(), _midiIns = new();

    private static string WorkingCopy => Path.Combine(AppSettings.Dir, "arbeitskopie.bin");
    private static string BackupDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "DC-192 Sicherungen");

    public MainWindow()
    {
        InitializeComponent();
        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBar);
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1400, 900));
        try { AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico")); } catch { }
        try { TitleIcon.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", "icon1024.png"))); } catch { }

        _img = LoadWorkingCopy();
        _img.Changed += (_, _) => _autosave!.Start();
        _autosave = DispatcherQueue.CreateTimer();
        _autosave.Interval = TimeSpan.FromSeconds(1);
        _autosave.IsRepeating = false;
        _autosave.Tick += (_, _) => SaveWorkingCopy();

        BuildScenesPage();
        BuildControlPage();
        BuildChasesPage();
        HelpText.Text = HelpContent.Text;
        PortRefresh_Click(null, null);
        HostBox.Text = _settings.Host;
        ConnMode.SelectedIndex = _settings.Mode;
        MidiChannelBox.Value = _settings.MidiChannel;
        LoadScene();
        RefreshChases();
        _ = MidiRefreshAsync();
        _ = AutoConnectAsync();
        StartWatchdog();
        Closed += (_, _) => { SaveWorkingCopy(); _bridge?.Dispose(); _midi.Dispose(); };
    }

    // ===================== working copy =====================
    private static Dc192Image LoadWorkingCopy()
    {
        try { if (File.Exists(WorkingCopy)) return new Dc192Image(File.ReadAllBytes(WorkingCopy)); } catch { }
        return new Dc192Image();
    }

    private void SaveWorkingCopy()
    {
        try { Directory.CreateDirectory(AppSettings.Dir); File.WriteAllBytes(WorkingCopy, _img.Data); } catch { }
    }

    private void ReplaceImage(Dc192Image img)
    {
        _img = img;
        _img.Changed += (_, _) => _autosave.Start();
        SaveWorkingCopy();
        LoadScene();
        RefreshChases();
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

        var card = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"];
        var stroke = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"];
        for (int f = 0; f < Dc192Image.Fixtures; f++)
        {
            var grid = new Grid { ColumnSpacing = 2, RowSpacing = 6 };
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int c = 0; c < Dc192Image.ChannelsPerFixture; c++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 28 });
            _fixtureGrids[f] = grid;
            for (int c = 0; c < Dc192Image.ChannelsPerFixture; c++)
            {
                int ch = f * Dc192Image.ChannelsPerFixture + c;
                var sp = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center };
                var val = new TextBlock { Text = "0", FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, FontFamily = new FontFamily("Consolas") };
                var sl = new Slider
                {
                    Orientation = Orientation.Vertical, Minimum = 0, Maximum = 255, StepFrequency = 1, Height = 190,
                    HorizontalAlignment = HorizontalAlignment.Center, Tag = ch, IsThumbToolTipEnabled = true
                };
                ToolTipService.SetToolTip(sl, $"Gerät {f + 1}, Kanal {c + 1} (DMX {ch + 1})");
                sl.ValueChanged += Slider_ValueChanged;
                var lbl = new TextBlock { Text = $"{c + 1}", FontSize = 11, Opacity = 0.6, HorizontalAlignment = HorizontalAlignment.Center };
                sp.Children.Add(val);
                sp.Children.Add(sl);
                sp.Children.Add(lbl);
                Grid.SetColumn(sp, c);
                Grid.SetRow(sp, 1);
                grid.Children.Add(sp);
                _sliders[ch] = sl;
                _values[ch] = val;
                _roleLabels[ch] = lbl;
            }
            int fx = f;
            _roles[f] = FixtureProfile.Parse(ProfileCode(f));

            // row 1: title + colour button
            var head = new Grid { ColumnSpacing = 8 };
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            head.Children.Add(new TextBlock { Text = $"Gerät {f + 1}", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            var dmx = new TextBlock { Text = $"DMX {f * 16 + 1}–{f * 16 + 16}", FontSize = 12, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(dmx, 1);
            head.Children.Add(dmx);
            var swatch = new Border { Width = 22, Height = 22, CornerRadius = new CornerRadius(11), BorderThickness = new Thickness(1), BorderBrush = stroke };
            var colorContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            colorContent.Children.Add(swatch);
            var colorText = new TextBlock { Text = "Farbe", VerticalAlignment = VerticalAlignment.Center };
            colorContent.Children.Add(colorText);
            _colorButtonTexts[f] = colorText;
            var colorBtn = new Button { Content = colorContent, Padding = new Thickness(8, 4, 10, 4) };
            colorBtn.Flyout = MakeColorFlyout(() => FixtureColor(fx), col => ApplyColor(new[] { fx }, col));
            Grid.SetColumn(colorBtn, 2);
            head.Children.Add(colorBtn);
            _swatches[f] = swatch;
            _colorButtons[f] = colorBtn;

            // row 2: lamp profile + Voll/Null
            var prof = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            var profBox = new ComboBox { Width = 185, PlaceholderText = "Lampentyp" };
            foreach (var p in FixtureProfile.Presets) profBox.Items.Add(p.Name);
            profBox.Items.Add("Eigene Belegung");
            var codeBox = new TextBox { Width = 175, PlaceholderText = "z. B. DRGBS", Text = ProfileCode(f), FontFamily = new FontFamily("Consolas") };
            ToolTipService.SetToolTip(codeBox, "Kanalbelegung ab Kanal 1: R G B W A(mber) U(V) D(immer) S(trobe), - = sonstiges");
            profBox.SelectedItem = FixtureProfile.PresetName(ProfileCode(f));
            profBox.SelectionChanged += (_, _) =>
            {
                var preset = FixtureProfile.Presets.FirstOrDefault(p => p.Name == profBox.SelectedItem as string);
                if (preset.Name == null) { codeBox.Focus(FocusState.Programmatic); return; }
                codeBox.Text = preset.Code;
                SetProfile(fx, preset.Code);
            };
            void commitCode()
            {
                var code = FixtureProfile.Normalize(codeBox.Text);
                codeBox.Text = code;
                SetProfile(fx, code);
                var name = FixtureProfile.PresetName(code);
                if (profBox.SelectedItem as string != name) profBox.SelectedItem = name;
            }
            codeBox.LostFocus += (_, _) => commitCode();
            codeBox.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) commitCode(); };
            prof.Children.Add(profBox);
            prof.Children.Add(codeBox);
            var full = new HyperlinkButton { Content = "Voll", Padding = new Thickness(4, 0, 4, 0), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            full.Click += (_, _) => SetFixture(fx, 255);
            var zero = new HyperlinkButton { Content = "Null", Padding = new Thickness(4, 0, 4, 0), FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            zero.Click += (_, _) => SetFixture(fx, 0);
            prof.Children.Add(full);
            prof.Children.Add(zero);

            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(head);
            panel.Children.Add(prof);
            panel.Children.Add(grid);
            FixturePanel.Children.Add(new Border
            {
                Child = panel, Background = card, BorderBrush = stroke, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 0, 10, 10)
            });
            UpdateRoleLabels(f);
        }
        FixtureScroller.SizeChanged += (_, _) => LayoutFixtures();
        AllColorButton.Flyout = MakeColorFlyout(
            () => Enumerable.Range(0, Dc192Image.Fixtures).Where(i => FixtureProfile.HasColor(_roles[i])).Select(FixtureColor).FirstOrDefault(Colors.White),
            col =>
            {
                var targets = Enumerable.Range(0, Dc192Image.Fixtures).Where(i => FixtureProfile.HasColor(_roles[i])).ToArray();
                if (targets.Length == 0) ShowInfo("Noch kein Gerät hat einen Lampentyp mit Farbkanälen (z. B. RGB). Wähle ihn oben in der Gerätekarte.", InfoBarSeverity.Warning);
                else ApplyColor(targets, col);
            });
    }

    /// <summary>Card width so that the cards fill the row exactly (flush with the toolbar above).</summary>
    private void LayoutFixtures()
    {
        const double gap = 10, contentRightPad = 24, minCard = 520;
        double avail = FixtureScroller.ActualWidth - contentRightPad;
        if (avail <= 0) return;
        int cols = Math.Max(1, (int)((avail + gap) / (minCard + gap)));
        FixturePanel.ItemWidth = Math.Floor((avail + gap) / cols * 100) / 100;
    }

    // ===================== colours / lamp profiles =====================
    private string ProfileCode(int f) => f < _settings.Profiles.Count ? FixtureProfile.Normalize(_settings.Profiles[f]) : "";

    private void SetProfile(int f, string code)
    {
        while (_settings.Profiles.Count < Dc192Image.Fixtures) _settings.Profiles.Add("");
        if (_settings.Profiles[f] == code && _roles[f] != null) { UpdateRoleLabels(f); return; }
        _settings.Profiles[f] = code;
        _settings.Save();
        _roles[f] = FixtureProfile.Parse(code);
        UpdateRoleLabels(f);
        UpdateSwatch(f);
    }

    private static SolidColorBrush RoleBrush(ChannelRole r) => new(r switch
    {
        ChannelRole.Red => Windows.UI.Color.FromArgb(255, 255, 80, 80),
        ChannelRole.Green => Windows.UI.Color.FromArgb(255, 80, 210, 100),
        ChannelRole.Blue => Windows.UI.Color.FromArgb(255, 90, 140, 255),
        ChannelRole.White => Windows.UI.Color.FromArgb(255, 240, 240, 240),
        ChannelRole.Amber => Windows.UI.Color.FromArgb(255, 255, 176, 0),
        ChannelRole.UV => Windows.UI.Color.FromArgb(255, 170, 110, 255),
        _ => Windows.UI.Color.FromArgb(255, 200, 200, 200)
    });

    private void UpdateRoleLabels(int f)
    {
        for (int c = 0; c < Dc192Image.ChannelsPerFixture; c++)
        {
            var role = _roles[f][c];
            var lbl = _roleLabels[f * 16 + c];
            if (role == ChannelRole.None)
            {
                lbl.Text = $"{c + 1}";
                lbl.Opacity = 0.6;
                lbl.FontWeight = FontWeights.Normal;
                lbl.ClearValue(TextBlock.ForegroundProperty);
            }
            else
            {
                lbl.Text = FixtureProfile.Label(role);
                lbl.Opacity = 1;
                lbl.FontWeight = FontWeights.SemiBold;
                lbl.Foreground = RoleBrush(role);
            }
            ToolTipService.SetToolTip(_sliders[f * 16 + c],
                $"Gerät {f + 1}, Kanal {c + 1} (DMX {f * 16 + c + 1}){(role == ChannelRole.None ? "" : " · " + FixtureProfile.LongName(role))}");
        }
        var segs = FixtureProfile.Segments(_roles[f]);
        bool color = segs.Length > 0;
        _colorButtons[f].IsEnabled = color;
        _colorButtonTexts[f].Text = segs.Length > 1 ? $"Alle {segs.Length} Segmente" : "Farbe";
        ToolTipService.SetToolTip(_colorButtons[f], !color ? "Erst einen Lampentyp mit R, G und B wählen"
            : segs.Length > 1 ? "Eine Farbe für alle Segmente dieses Geräts" : "Farbe wählen");
        BuildSegmentBar(f, segs);
    }

    /// <summary>One colour button above the sliders of every colour segment (cell) of a fixture.</summary>
    private void BuildSegmentBar(int f, int[][] segs)
    {
        var grid = _fixtureGrids[f];
        foreach (var old in _segmentBars[f]) grid.Children.Remove(old.Button);
        _segmentBars[f].Clear();
        var stroke = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"];
        for (int i = 0; i < segs.Length; i++)
        {
            var seg = segs[i];
            int first = seg.Min(), last = seg.Max();
            var sw = new Border { Height = 14, CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1), BorderBrush = stroke };
            var btn = new Button
            {
                Content = sw, Padding = new Thickness(3), HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            int fx = f, n = i;
            ToolTipService.SetToolTip(btn, segs.Length > 1 ? $"Segment {n + 1}: Farbe wählen (Kanal {first + 1}–{last + 1})" : "Farbe wählen");
            btn.Flyout = MakeColorFlyout(() => SegmentColor(fx, seg), col => ApplySegments(fx, new[] { seg }, col));
            Grid.SetRow(btn, 0);
            Grid.SetColumn(btn, first);
            Grid.SetColumnSpan(btn, last - first + 1);
            grid.Children.Add(btn);
            _segmentBars[f].Add((btn, sw, seg));
        }
        UpdateSwatch(f);
    }

    private Windows.UI.Color SegmentColor(int f, int[] seg)
    {
        var (r, g, b) = FixtureProfile.GetColor(_img.GetScene(SceneIdx), f, _roles[f], seg);
        return Windows.UI.Color.FromArgb(255, r, g, b);
    }

    private void ApplySegments(int f, int[][] segs, Windows.UI.Color col)
    {
        var v = _img.GetScene(SceneIdx);
        FixtureProfile.ApplyColor(v, f, _roles[f], segs, col.R, col.G, col.B);
        _img.SetScene(SceneIdx, v);
        LoadScene();
    }

    private Windows.UI.Color FixtureColor(int f)
    {
        var (r, g, b) = FixtureProfile.GetColor(_img.GetScene(SceneIdx), f, _roles[f]);
        return Windows.UI.Color.FromArgb(255, r, g, b);
    }

    private void UpdateSwatch(int f)
    {
        if (_swatches[f] == null) return;
        var scene = _img.GetScene(SceneIdx);
        double d = FixtureProfile.GetDimmer(scene, f, _roles[f]);
        SolidColorBrush Brush((byte r, byte g, byte b) c) => new(Windows.UI.Color.FromArgb(255, (byte)(c.r * d), (byte)(c.g * d), (byte)(c.b * d)));
        _swatches[f].Background = FixtureProfile.Segments(_roles[f]).Length == 0
            ? new SolidColorBrush(Colors.Transparent) : Brush(FixtureProfile.GetColor(scene, f, _roles[f]));
        foreach (var (_, sw, seg) in _segmentBars[f]) sw.Background = Brush(FixtureProfile.GetColor(scene, f, _roles[f], seg));
    }

    private void ApplyColor(int[] fixtures, Windows.UI.Color col)
    {
        var v = _img.GetScene(SceneIdx);
        foreach (var f in fixtures) FixtureProfile.ApplyColor(v, f, _roles[f], col.R, col.G, col.B);
        _img.SetScene(SceneIdx, v);
        LoadScene();
    }

    private static readonly (string Name, Windows.UI.Color Color)[] QuickColors =
    {
        ("Rot", Windows.UI.Color.FromArgb(255, 255, 0, 0)), ("Orange", Windows.UI.Color.FromArgb(255, 255, 100, 0)),
        ("Gelb", Windows.UI.Color.FromArgb(255, 255, 200, 0)), ("Grün", Windows.UI.Color.FromArgb(255, 0, 255, 0)),
        ("Cyan", Windows.UI.Color.FromArgb(255, 0, 255, 255)), ("Blau", Windows.UI.Color.FromArgb(255, 0, 0, 255)),
        ("Lila", Windows.UI.Color.FromArgb(255, 140, 0, 255)), ("Magenta", Windows.UI.Color.FromArgb(255, 255, 0, 200)),
        ("Pink", Windows.UI.Color.FromArgb(255, 255, 80, 140)), ("Warmweiß", Windows.UI.Color.FromArgb(255, 255, 190, 120)),
        ("Weiß", Windows.UI.Color.FromArgb(255, 255, 255, 255)), ("Aus", Windows.UI.Color.FromArgb(255, 0, 0, 0)),
    };

    private Flyout MakeColorFlyout(Func<Windows.UI.Color> current, Action<Windows.UI.Color> apply)
    {
        bool suppress = false;
        var picker = new ColorPicker
        {
            IsAlphaEnabled = false, IsMoreButtonVisible = false, ColorSpectrumShape = ColorSpectrumShape.Ring,
            IsColorSliderVisible = true, IsColorChannelTextInputVisible = false, IsHexInputVisible = true
        };
        picker.ColorChanged += (_, e) => { if (!suppress) apply(e.NewColor); };
        var quick = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, MaximumRowsOrColumns = 6, ItemWidth = 46, ItemHeight = 40 };
        foreach (var (name, color) in QuickColors)
        {
            var b = new Button
            {
                Width = 40, Height = 34, Padding = new Thickness(0), CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(color), BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(80, 128, 128, 128))
            };
            ToolTipService.SetToolTip(b, name);
            b.Click += (_, _) => { suppress = true; picker.Color = color; suppress = false; apply(color); };
            quick.Children.Add(b);
        }
        var body = new StackPanel { Spacing = 12 };
        body.Children.Add(new TextBlock { Text = "Schnellwahl", Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] });
        body.Children.Add(quick);
        body.Children.Add(picker);
        body.Children.Add(new TextBlock
        {
            Text = "Mit Weißkanal wird der Weißanteil auf W gelegt. Ein Dimmer auf 0 wird auf voll gesetzt.",
            TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.7, MaxWidth = 300
        });
        var fl = new Flyout { Content = body };
        fl.Opening += (_, _) => { suppress = true; picker.Color = current(); suppress = false; };
        return fl;
    }

    private int SceneIdx => Dc192Image.SceneIndex(_bank, _scene);

    private void LoadScene()
    {
        _updating = true;
        var v = _img.GetScene(SceneIdx);
        for (int i = 0; i < Dc192Image.Channels; i++) { _sliders[i].Value = v[i]; _values[i].Text = v[i].ToString(); }
        _updating = false;
        for (int f = 0; f < Dc192Image.Fixtures; f++) UpdateSwatch(f);
        UpdateSceneButtons();
    }

    private void UpdateSceneButtons()
    {
        for (int s = 0; s < Dc192Image.ScenesPerBank; s++)
        {
            bool rec = _img.IsRecorded(Dc192Image.SceneIndex(_bank, s));
            _sceneButtons[s].IsChecked = s == _scene;
            _sceneButtons[s].Content = rec ? $"{s + 1}" : $"{s + 1}·";
            ToolTipService.SetToolTip(_sceneButtons[s], rec ? "Szene belegt" : "Szene leer (wird beim Bearbeiten angelegt)");
        }
        TitleState.Text = $"· {Dc192Image.SceneName(SceneIdx)} · {_img.RecordedSceneCount} Szenen belegt · {(_bridge?.Description ?? "keine Bridge")}";
    }

    private void Slider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        var sl = (Slider)sender;
        int ch = (int)sl.Tag;
        _values[ch].Text = ((int)e.NewValue).ToString();
        if (_updating) return;
        bool wasRecorded = _img.IsRecorded(SceneIdx);
        _img.SetChannel(SceneIdx, ch, (byte)e.NewValue);
        UpdateSwatch(ch / Dc192Image.ChannelsPerFixture);
        if (!wasRecorded) UpdateSceneButtons();
    }

    private void SetFixture(int f, byte value)
    {
        var v = _img.GetScene(SceneIdx);
        for (int c = 0; c < Dc192Image.ChannelsPerFixture; c++) v[f * 16 + c] = value;
        _img.SetScene(SceneIdx, v);
        LoadScene();
    }

    private void BankBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (BankBox.SelectedIndex < 0) return;
        _bank = BankBox.SelectedIndex;
        if (_sliders[0] != null) LoadScene();
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        _clip = _img.GetScene(SceneIdx);
        PasteButton.IsEnabled = true;
        ShowInfo($"{Dc192Image.SceneName(SceneIdx)} kopiert.", InfoBarSeverity.Informational);
    }

    private void Paste_Click(object sender, RoutedEventArgs e)
    {
        if (_clip == null) return;
        _img.SetScene(SceneIdx, _clip);
        LoadScene();
    }

    private void Zero_Click(object sender, RoutedEventArgs e)
    {
        _img.ClearScene(SceneIdx);
        LoadScene();
    }

    // ----- app-side event log (shown in "Diagnose") -----
    private readonly List<string> _appLog = new();

    private void AppLog(string text)
    {
        _appLog.Add($"{DateTime.Now:HH:mm:ss} {text.Replace("\n", " | ")}");
        if (_appLog.Count > 300) _appLog.RemoveRange(0, _appLog.Count - 300);
    }

    private void ShowInfo(string msg, InfoBarSeverity sev, string? title = null)
    {
        if (sev is InfoBarSeverity.Error or InfoBarSeverity.Warning) AppLog($"{(sev == InfoBarSeverity.Error ? "Fehler" : "Hinweis")}: {(title != null ? title + ": " : "")}{msg}");
        Info.Title = title ?? "";
        Info.Message = msg;
        Info.Severity = sev;
        Info.IsOpen = true;
    }

    // ===================== files =====================
    private nint Hwnd => WinRT.Interop.WindowNative.GetWindowHandle(this);

    private async void Open_Click(object sender, RoutedEventArgs e)
    {
        var p = new FileOpenPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(p, Hwnd);
        p.FileTypeFilter.Add(".bin");
        p.FileTypeFilter.Add("*");
        var f = await p.PickSingleFileAsync();
        if (f == null) return;
        try
        {
            var img = new Dc192Image(await File.ReadAllBytesAsync(f.Path));
            ReplaceImage(img);
            ShowInfo($"{f.Name} geladen ({img.RecordedSceneCount} Szenen belegt).", InfoBarSeverity.Success);
        }
        catch (Exception ex) { ShowInfo(ex.Message, InfoBarSeverity.Error, "Datei nicht lesbar"); }
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        var p = new FileSavePicker { SuggestedFileName = $"dc192_{DateTime.Now:yyyy-MM-dd}" };
        WinRT.Interop.InitializeWithWindow.Initialize(p, Hwnd);
        p.FileTypeChoices.Add("DC-192-Speicherabbild", new List<string> { ".bin" });
        var f = await p.PickSaveFileAsync();
        if (f == null) return;
        await File.WriteAllBytesAsync(f.Path, _img.Data);
        ShowInfo($"Gespeichert: {f.Path}", InfoBarSeverity.Success);
    }

    // ===================== console transfer =====================
    private async Task<bool> EnsureBridgeAsync()
    {
        if (_bridge != null) return true;
        if (await TryConnectAsync(false)) return true;
        Nav.SelectedItem = Nav.MenuItems.OfType<NavigationViewItem>().First(i => (string)i.Tag == "connection");
        ShowInfo("Bitte zuerst die Bridge verbinden (Seite „Verbindung“).", InfoBarSeverity.Warning);
        return false;
    }

    private async Task<bool> RunWithProgressAsync(string title, string instructions,
        Func<IProgress<(string text, double frac)>, CancellationToken, Task> work)
    {
        using var cts = new CancellationTokenSource();
        _busy++;
        try { return await RunWithProgressCoreAsync(title, instructions, work, cts); }
        finally { _busy--; }
    }

    private async Task<bool> RunWithProgressCoreAsync(string title, string instructions,
        Func<IProgress<(string text, double frac)>, CancellationToken, Task> work, CancellationTokenSource cts)
    {
        var status = new TextBlock { Text = "…", Opacity = 0.8 };
        var bar = new ProgressBar { Minimum = 0, Maximum = 1, Value = 0 };
        var body = new StackPanel { Spacing = 12, MinWidth = 420 };
        body.Children.Add(new TextBlock { Text = instructions, TextWrapping = TextWrapping.Wrap });
        body.Children.Add(bar);
        body.Children.Add(status);
        var dlg = new ContentDialog { Title = title, Content = body, CloseButtonText = "Abbrechen", XamlRoot = Content.XamlRoot };
        Exception? error = null;
        bool ok = false;
        var progress = new Progress<(string text, double frac)>(p => { status.Text = p.text; bar.Value = p.frac; });
        dlg.Opened += async (_, _) =>
        {
            try { await work(progress, cts.Token); ok = true; }
            catch (OperationCanceledException) { }
            catch (Exception ex) { error = ex; }
            dlg.Hide();
        };
        await dlg.ShowAsync();
        cts.Cancel();
        if (error != null) ShowInfo(error.Message, InfoBarSeverity.Error, "Fehler");
        return ok;
    }

    private async Task<bool> ConfirmAsync(string title, string text, string primary)
    {
        var dlg = new ContentDialog
        {
            Title = title, Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = primary, CloseButtonText = "Abbrechen", DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot
        };
        return await dlg.ShowAsync() == ContentDialogResult.Primary;
    }

    private async void ReadConsole_Click(object sender, RoutedEventArgs e)
    {
        if (!await EnsureBridgeAsync()) return;
        var b = _bridge!;
        try { await b.ResetReceiveAsync(); }
        catch (Exception ex) { ShowInfo(ex.Message, InfoBarSeverity.Error, "Bridge"); return; }
        byte[]? data = null;
        bool ok = await RunWithProgressAsync("Pult-Speicher lesen",
            "1. Schalter MIDI/DMX auf DMX, Pult ausschalten.\n" +
            "2. FIXTURE 2 + FIXTURE 3 + SCENE 1 gedrückt halten und das Pult einschalten – im Display steht „rEAd“.\n" +
            "3. SCENE 7 + SCENE 8 gedrückt halten, bis „101“ erscheint (die Übertragung läuft nur, solange die Tasten gehalten werden).",
            async (p, ct) => data = await Transfer.ReceiveFromConsoleAsync(b, p, ct));
        if (!ok || data == null) return;
        try
        {
            Directory.CreateDirectory(BackupDir);
            var path = Path.Combine(BackupDir, $"dc192_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.bin");
            await File.WriteAllBytesAsync(path, data);
            var img = new Dc192Image(data);
            ReplaceImage(img);
            ShowInfo($"Gelesen: {img.RecordedSceneCount} Szenen belegt. Sicherung: {path}. Das Pult jetzt aus- und wieder einschalten.",
                InfoBarSeverity.Success, "Pult gelesen");
        }
        catch (Exception ex) { ShowInfo(ex.Message, InfoBarSeverity.Error); }
    }

    private async void WriteConsole_Click(object sender, RoutedEventArgs e)
    {
        if (!_img.LooksValid) { ShowInfo("Das Abbild sieht nicht wie ein DC-192-Speicher aus (Kopf fehlt).", InfoBarSeverity.Error); return; }
        if (!await EnsureBridgeAsync()) return;
        if (!await ConfirmAsync("An Pult senden",
                "Das überschreibt den GESAMTEN Speicher des Pults (alle Szenen, Chases und Einstellungen) mit dem Stand in dieser App.\n\n" +
                "Vorbereitung am Pult:\n1. Schalter auf DMX, Pult ausschalten.\n" +
                "2. FIXTURE 2 + FIXTURE 3 + SCENE 2 gedrückt halten und einschalten – „rEAd“ blinkt.\n\nDann hier auf „Senden“ klicken.",
                "Senden")) return;
        var b = _bridge!;
        var data = (byte[])_img.Data.Clone();
        bool ok = await RunWithProgressAsync("An Pult senden",
            "Das Pult zeigt „reCe“, solange Daten ankommen. Die Übertragung dauert etwa eine Minute.",
            (p, ct) => Transfer.SendToConsoleAsync(b, data, p, ct));
        if (ok) ShowInfo("Fertig. Das Pult sollte „101“ zeigen. Danach aus- und wieder einschalten.", InfoBarSeverity.Success, "Gesendet");
    }

    // ===================== chases =====================
    private int _chase;
    private List<int> _chaseSteps = new();
    private bool _chaseUpdating;

    private void BuildChasesPage()
    {
        for (int b = 1; b <= Dc192Image.Banks; b++) ChaseBankBox.Items.Add($"Bank {b}");
        for (int s = 1; s <= Dc192Image.ScenesPerBank; s++) ChaseSceneBox.Items.Add($"{s}");
        ChaseBankBox.SelectedIndex = 0;
        ChaseSceneBox.SelectedIndex = 0;
    }

    private static string ChaseSummary(Dc192Image img, int c)
    {
        var n = img.ChaseSteps(c).Count;
        return n == 0 ? "leer" : n == 1 ? "1 Step" : $"{n} Steps";
    }

    private void RefreshChases()
    {
        _chaseUpdating = true;
        ChaseListView.Items.Clear();
        for (int c = 0; c < Dc192Image.Chases; c++)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Padding = new Thickness(0, 4, 0, 4) };
            row.Children.Add(new TextBlock { Text = $"Chase {c + 1}", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Width = 80 });
            row.Children.Add(new TextBlock { Text = ChaseSummary(_img, c), Opacity = 0.7 });
            ChaseListView.Items.Add(row);
        }
        ChaseListView.SelectedIndex = _chase;
        _chaseUpdating = false;
        LoadChase(_chase);
    }

    private void ChaseListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_chaseUpdating || ChaseListView.SelectedIndex < 0) return;
        _chase = ChaseListView.SelectedIndex;
        LoadChase(_chase);
    }

    private void LoadChase(int c, IEnumerable<int>? select = null)
    {
        _chaseSteps = _img.ChaseSteps(c);
        ChaseTitle.Text = $"Chase {c + 1} · {ChaseSummary(_img, c)}";
        _chaseUpdating = true;
        ChaseStepsView.Items.Clear();
        for (int i = 0; i < _chaseSteps.Count; i++)
        {
            int s = _chaseSteps[i];
            bool rec = _img.IsRecorded(s);
            var row = new Grid { ColumnSpacing = 12, Padding = new Thickness(0, 2, 0, 2), Tag = s };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(new TextBlock { Text = $"{i + 1}.", Opacity = 0.6, HorizontalTextAlignment = TextAlignment.Right });
            var name = new TextBlock { Text = Dc192Image.SceneName(s) };
            Grid.SetColumn(name, 1);
            row.Children.Add(name);
            var info = new TextBlock { Text = rec ? "" : "Szene leer (Blackout)", Opacity = 0.6, FontStyle = Windows.UI.Text.FontStyle.Italic };
            Grid.SetColumn(info, 2);
            row.Children.Add(info);
            ChaseStepsView.Items.Add(row);
        }
        if (select != null)
            foreach (int i in select)
                if (i >= 0 && i < ChaseStepsView.Items.Count) ChaseStepsView.SelectRange(new Microsoft.UI.Xaml.Data.ItemIndexRange(i, 1));
        _chaseUpdating = false;
        UpdateChaseButtons();
    }

    private void SaveChase(IEnumerable<int>? select = null)
    {
        _img.SetChaseSteps(_chase, _chaseSteps);
        if (ChaseListView.Items[_chase] is StackPanel sp && sp.Children[1] is TextBlock t) t.Text = ChaseSummary(_img, _chase);
        LoadChase(_chase, select);
    }

    private List<int> SelectedStepIndices()
        => ChaseStepsView.SelectedRanges.SelectMany(r => Enumerable.Range(r.FirstIndex, (int)r.Length)).OrderBy(i => i).ToList();

    private void UpdateChaseButtons()
    {
        var sel = SelectedStepIndices();
        ChaseUpButton.IsEnabled = sel.Count > 0 && sel[0] > 0;
        ChaseDownButton.IsEnabled = sel.Count > 0 && sel[^1] < _chaseSteps.Count - 1;
        ChaseRemoveButton.IsEnabled = sel.Count > 0;
        ChaseOpenButton.IsEnabled = sel.Count == 1;
        ChaseHint.Text = _chaseSteps.Count >= Dc192Image.MaxChaseSteps ? "Maximal 240 Steps erreicht." : "Reihenfolge auch per Ziehen änderbar.";
    }

    private void ChaseStepsView_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (!_chaseUpdating) UpdateChaseButtons(); }

    /// <summary>New steps go after the last selected step, otherwise at the end.</summary>
    private void InsertSteps(IReadOnlyList<int> scenes)
    {
        int room = Dc192Image.MaxChaseSteps - _chaseSteps.Count;
        if (room <= 0) { ShowInfo("Ein Chase hat höchstens 240 Steps.", InfoBarSeverity.Warning); return; }
        var add = scenes.Take(room).ToList();
        var sel = SelectedStepIndices();
        int at = sel.Count > 0 ? sel[^1] + 1 : _chaseSteps.Count;
        _chaseSteps.InsertRange(at, add);
        SaveChase(Enumerable.Range(at, add.Count));
        if (add.Count < scenes.Count) ShowInfo($"Nur {add.Count} Steps eingefügt: Ein Chase hat höchstens 240 Steps.", InfoBarSeverity.Warning);
    }

    private void ChaseAddStep_Click(object sender, RoutedEventArgs e)
        => InsertSteps(new[] { Dc192Image.SceneIndex(Math.Max(0, ChaseBankBox.SelectedIndex), Math.Max(0, ChaseSceneBox.SelectedIndex)) });

    /// <summary>Like [Music/Bkc]+[Midi/Rec] on the console: all 8 scenes of the bank, recorded or not.</summary>
    private void ChaseAddBank_Click(object sender, RoutedEventArgs e)
    {
        int b = Math.Max(0, ChaseBankBox.SelectedIndex);
        InsertSteps(Enumerable.Range(0, Dc192Image.ScenesPerBank).Select(s => Dc192Image.SceneIndex(b, s)).ToList());
    }

    private void ChaseRemove_Click(object sender, RoutedEventArgs e)
    {
        var sel = SelectedStepIndices();
        foreach (int i in sel.OrderByDescending(i => i)) _chaseSteps.RemoveAt(i);
        int next = sel.Count > 0 ? Math.Min(sel[0], _chaseSteps.Count - 1) : -1;
        SaveChase(next >= 0 ? new[] { next } : null);
    }

    private void MoveSteps(int dir)
    {
        var sel = SelectedStepIndices();
        if (sel.Count == 0) return;
        if (dir < 0 && sel[0] == 0 || dir > 0 && sel[^1] == _chaseSteps.Count - 1) return;
        foreach (int i in dir < 0 ? sel : sel.AsEnumerable().Reverse())
            (_chaseSteps[i], _chaseSteps[i + dir]) = (_chaseSteps[i + dir], _chaseSteps[i]);
        SaveChase(sel.Select(i => i + dir));
    }

    private void ChaseUp_Click(object sender, RoutedEventArgs e) => MoveSteps(-1);
    private void ChaseDown_Click(object sender, RoutedEventArgs e) => MoveSteps(1);

    private async void ChaseClear_Click(object sender, RoutedEventArgs e)
    {
        if (_chaseSteps.Count == 0) return;
        var dlg = new ContentDialog
        {
            Title = $"Chase {_chase + 1} leeren?",
            Content = $"Alle {_chaseSteps.Count} Steps werden entfernt. Die Szenen selbst bleiben erhalten.",
            PrimaryButtonText = "Leeren", CloseButtonText = "Abbrechen", DefaultButton = ContentDialogButton.Close,
            XamlRoot = Content.XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        _chaseSteps.Clear();
        SaveChase();
    }

    private void ChaseStepsView_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
    {
        _chaseSteps = ChaseStepsView.Items.OfType<Grid>().Select(g => (int)g.Tag).ToList();
        var moved = args.Items.OfType<Grid>().Select(g => ChaseStepsView.Items.IndexOf(g)).ToList();
        SaveChase(moved);
    }

    private void OpenStepScene()
    {
        var sel = SelectedStepIndices();
        if (sel.Count != 1) return;
        int s = _chaseSteps[sel[0]];
        _bank = s / Dc192Image.ScenesPerBank;
        _scene = s % Dc192Image.ScenesPerBank;
        BankBox.SelectedIndex = _bank;
        LoadScene();
        Nav.SelectedItem = Nav.MenuItems.OfType<NavigationViewItem>().First(i => (string)i.Tag == "scenes");
    }

    private void ChaseOpen_Click(object sender, RoutedEventArgs e) => OpenStepScene();
    private void ChaseStepsView_DoubleTapped(object sender, Microsoft.UI.Xaml.Input.DoubleTappedRoutedEventArgs e) => OpenStepScene();

    // ===================== connection =====================
    private const int ModeUsb = 0, ModeWifi = 1, ModeBle = 2;
    private JsonElement? _cfg;
    /// <summary>True once a connection worked and the user has not pressed "Trennen": keep it alive.</summary>
    private bool _wantConnected;
    private int _busy, _healthFails, _reconnectTries;
    private bool _watchRunning;
    private DispatcherQueueTimer? _watch;

    private void StartWatchdog()
    {
        _watch = DispatcherQueue.CreateTimer();
        _watch.Interval = TimeSpan.FromSeconds(4);
        _watch.Tick += async (_, _) => await WatchdogTickAsync();
        _watch.Start();
    }

    /// <summary>Checks the link every few seconds and reconnects to the last bridge if it was lost.</summary>
    private async Task WatchdogTickAsync()
    {
        if (_watchRunning || _busy > 0 || !_wantConnected) return;
        _watchRunning = true;
        try
        {
            if (_bridge is IBridge b)
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(b is BleBridge ? 8 : 5));
                    var st = await b.GetStatusAsync(cts.Token);
                    _healthFails = 0;
                    if (_bridge == b) ConnStatus.Text = StatusLine(b, st);
                }
                catch when (_bridge == b)
                {
                    if (++_healthFails >= 2) LoseConnection();
                }
                catch { }
            }
            else if (UiMatchesLastConnection())
            {
                _reconnectTries++;
                if (await TryConnectAsync(true))
                {
                    ShowInfo("Verbindung zur Bridge wiederhergestellt.", InfoBarSeverity.Success);
                    _reconnectTries = 0;
                }
                else ConnStatus.Text = $"Verbindung verloren – verbinde automatisch neu (Versuch {_reconnectTries}) …\n{ConnStatus.Text}";
            }
        }
        finally { _watchRunning = false; }
    }

    private void LoseConnection()
    {
        AppLog("Verbindung verloren" + (_bridge != null ? $" ({_bridge.Description})" : ""));
        _bridge?.Dispose();
        _bridge = null;
        _cfg = null;
        _healthFails = 0;
        _reconnectTries = 0;
        CfgPanel.Visibility = Visibility.Collapsed;
        ConnStatus.Text = "Verbindung verloren – verbinde automatisch neu …";
        UpdateSceneButtons();
    }

    /// <summary>Auto-reconnect only to exactly what worked last time (never to some other COM port).</summary>
    private bool UiMatchesLastConnection() => ConnMode.SelectedIndex == _settings.Mode && _settings.Mode switch
    {
        ModeUsb => !string.IsNullOrEmpty(_settings.Port) && PortBox.SelectedItem as string == _settings.Port,
        ModeBle => _settings.BleAddress != 0 && BleBox.SelectedItem is BleDeviceInfo d && d.Address == _settings.BleAddress,
        _ => HostBox.Text.Trim() == _settings.Host,
    };

    private void ConnMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        int m = ConnMode.SelectedIndex;
        SerialPanel.Visibility = m == ModeUsb ? Visibility.Visible : Visibility.Collapsed;
        HostBox.Visibility = m == ModeWifi ? Visibility.Visible : Visibility.Collapsed;
        BlePanel.Visibility = m == ModeBle ? Visibility.Visible : Visibility.Collapsed;
        if (m == ModeBle && BleBox.Items.Count == 0 && _settings.BleAddress != 0)
        {
            BleBox.Items.Add(new BleDeviceInfo(_settings.BleAddress, string.IsNullOrEmpty(_settings.BleName) ? "DC192-Bridge" : _settings.BleName, 0));
            BleBox.SelectedIndex = 0;
        }
    }

    private void PortRefresh_Click(object? sender, RoutedEventArgs? e)
    {
        PortBox.Items.Clear();
        foreach (var p in SerialBridge.Ports()) PortBox.Items.Add(p);
        if (PortBox.Items.Contains(_settings.Port)) PortBox.SelectedItem = _settings.Port;
        else if (PortBox.Items.Count > 0) PortBox.SelectedIndex = 0;
    }

    private async void BleScan_Click(object sender, RoutedEventArgs e)
    {
        BleScanButton.IsEnabled = false;
        BleScanRing.IsActive = true;
        try
        {
            var list = await BleBridge.ScanAsync(TimeSpan.FromSeconds(4));
            BleBox.Items.Clear();
            foreach (var d in list) BleBox.Items.Add(d);
            var last = list.FirstOrDefault(d => d.Address == _settings.BleAddress);
            if (last != null) BleBox.SelectedItem = last;
            else if (list.Count > 0) BleBox.SelectedIndex = 0;
            if (list.Count == 0) ShowInfo("Keine Bridge gefunden. Steckt sie im Pult, und ist Bluetooth in der Bridge eingeschaltet?", InfoBarSeverity.Warning, "Bluetooth");
        }
        catch (Exception ex)
        {
            ShowInfo(BleError(ex), InfoBarSeverity.Error, "Bluetooth");
        }
        finally
        {
            BleScanButton.IsEnabled = true;
            BleScanRing.IsActive = false;
        }
    }

    private static string BleError(Exception ex) =>
        ex.HResult == unchecked((int)0x8007048F) || ex.Message.Contains("RadioNotAvailable") || ex is UnauthorizedAccessException
            ? "Bluetooth ist an diesem PC nicht verfügbar oder ausgeschaltet (Windows-Einstellungen → Bluetooth und Geräte)."
            : ex.Message;

    private async Task AutoConnectAsync()
    {
        // Only auto-connect to what worked last time, never to some other COM port or device.
        if (_settings.Mode == ModeUsb && (string.IsNullOrEmpty(_settings.Port) || PortBox.SelectedItem as string != _settings.Port)) return;
        if (_settings.Mode == ModeBle && _settings.BleAddress == 0) return;
        _wantConnected = true;
        if (!await TryConnectAsync(true)) ConnStatus.Text = "Bridge nicht erreichbar – verbinde automatisch, sobald sie da ist …";
    }

    private static string StatusLine(IBridge b, BridgeStatus st)
    {
        var sb = new StringBuilder($"Verbunden: {b.Description}\nFirmware {st.Firmware}");
        if (st.Board != "") sb.Append($" · {st.Board}");
        sb.Append($"\nWLAN: {WifiText(st)}");
        if (st.WifiError != "" && st.Wifi != "sta") sb.Append($"\n⚠ Heimnetz: {st.WifiError}");
        if (st.Ble != "") sb.Append($" · Bluetooth: {(st.Ble == "off" ? "aus" : "an")} ({st.BleName})");
        return sb.ToString();
    }

    private static string WifiText(BridgeStatus st) => st.Wifi switch
    {
        "off" => "aus",
        "ap" => $"eigenes Netz {st.Ssid} ({st.Ip})",
        "sta" => $"{st.Ssid} ({st.Ip}{(st.Host != "" ? ", " + st.Host + ".local" : "")}{(st.Rssi != 0 ? $", {st.Rssi} dBm" : "")})",
        "connecting" => $"verbinde mit {st.Ssid} …",
        _ => $"{st.Wifi} {st.Ssid} {st.Ip}".Trim(),
    };

    private async Task<bool> TryConnectAsync(bool quiet)
    {
        _bridge?.Dispose();
        _bridge = null;
        _cfg = null;
        CfgPanel.Visibility = Visibility.Collapsed;
        IBridge? b = null;
        try
        {
            switch (ConnMode.SelectedIndex)
            {
                case ModeUsb:
                    if (PortBox.SelectedItem is not string port) throw new InvalidOperationException("Kein COM-Port gewählt.");
                    b = new SerialBridge(port);
                    await Task.Delay(300);
                    _settings.Port = port;
                    break;
                case ModeBle:
                    if (BleBox.SelectedItem is not BleDeviceInfo dev) throw new InvalidOperationException("Keine Bridge gewählt – bitte „Suchen“ drücken.");
                    ConnStatus.Text = "Verbinde per Bluetooth …";
                    BleBridge bb;
                    try { bb = await BleBridge.ConnectAsync(dev.Address); }
                    catch (Exception ex) { throw new InvalidOperationException(BleError(ex), ex); }
                    bb.Disconnected += () => DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_bridge != bb) return;
                        LoseConnection();
                    });
                    b = bb;
                    _settings.BleAddress = dev.Address;
                    _settings.BleName = dev.Name;
                    break;
                default:
                    b = new HttpBridge(HostBox.Text.Trim());
                    _settings.Host = HostBox.Text.Trim();
                    break;
            }
            var st = await b.GetStatusAsync();
            _bridge = b;
            if (b is BleBridge && st.BleName != "") _settings.BleName = st.BleName;
            _settings.Mode = ConnMode.SelectedIndex;
            _settings.Save();
            _wantConnected = true;
            _healthFails = 0;
            ConnStatus.Text = StatusLine(b, st);
            AppLog($"Verbunden: {b.Description}, Firmware {st.Firmware}, WLAN {st.Wifi}{(st.WifiError != "" ? " (" + st.WifiError + ")" : "")}");
            UpdateSceneButtons();
            return true;
        }
        catch (Exception ex)
        {
            b?.Dispose();
            ConnStatus.Text = "Nicht verbunden: " + ex.Message;
            AppLog("Verbindung fehlgeschlagen: " + ex.Message);
            if (!quiet) ShowInfo(ex.Message, InfoBarSeverity.Error, "Verbindung fehlgeschlagen");
            UpdateSceneButtons();
            return false;
        }
    }

    private async void Connect_Click(object sender, RoutedEventArgs e) => await TryConnectAsync(false);

    private void Disconnect_Click(object sender, RoutedEventArgs e)
    {
        AppLog("Getrennt (Knopf „Trennen“)");
        _wantConnected = false;
        _bridge?.Dispose();
        _bridge = null;
        _cfg = null;
        CfgPanel.Visibility = Visibility.Collapsed;
        ConnStatus.Text = "Getrennt.";
        UpdateSceneButtons();
    }

    // ----- bridge settings -----
    private static string CfgStr(JsonElement c, string k) => c.TryGetProperty(k, out var v) ? (v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString()) : "";
    private static int CfgInt(JsonElement c, string k) => c.TryGetProperty(k, out var v) && v.TryGetInt32(out var x) ? x : 0;
    private static bool CfgBool(JsonElement c, string k) => c.TryGetProperty(k, out var v) && (v.ValueKind == JsonValueKind.True || (v.ValueKind == JsonValueKind.Number && v.GetInt32() != 0));

    private async void CfgLoad_Click(object sender, RoutedEventArgs e)
    {
        if (!await EnsureBridgeAsync()) return;
        try
        {
            var c = await _bridge!.GetConfigAsync();
            _cfg = c;
            CfgInfo.Text = $"Board: {CfgStr(c, "board")}";
            CfgBle.IsOn = CfgBool(c, "ble");
            CfgBleName.Text = CfgStr(c, "ble_name");
            CfgWifi.IsOn = CfgBool(c, "wifi");
            CfgSsid.Text = CfgStr(c, "ssid");
            CfgPass.Password = "";
            CfgPass.PlaceholderText = CfgBool(c, "pass_set") ? "gespeichert – leer lassen = unverändert" : "";
            CfgAp.IsOn = CfgBool(c, "ap");
            CfgApSsid.Text = CfgStr(c, "ap_ssid");
            CfgApPass.Password = "";
            bool apSet = CfgBool(c, "ap_pass_set");
            CfgApOpen.IsChecked = !apSet;
            CfgApPass.PlaceholderText = apSet ? "gespeichert – leer lassen = unverändert" : "";
            CfgHost.Text = CfgStr(c, "host");
            CfgTxGap.Value = CfgInt(c, "tx_gap");
            CfgBaud.Value = CfgInt(c, "baud");
            CfgMidiPin.Value = CfgInt(c, "midi_pin");
            CfgMidiPin.Header = $"MIDI-GPIO (Standard {CfgInt(c, "midi_pin_default")})";
            CfgPanel.Visibility = Visibility.Visible;
        }
        catch (Exception ex) { ShowInfo(ex.Message, InfoBarSeverity.Error, "Bridge-Einstellungen"); }
    }

    private async void CfgSave_Click(object sender, RoutedEventArgs e)
    {
        if (_cfg is not JsonElement c || !await EnsureBridgeAsync()) return;
        var ch = new List<KeyValuePair<string, string>>();
        void Str(string key, string val) { if (val != CfgStr(c, key)) ch.Add(new(key, val)); }
        void Bool(string key, bool val) { if (val != CfgBool(c, key)) ch.Add(new(key, val ? "1" : "0")); }
        void Int(string key, double val) { if (!double.IsNaN(val) && (int)val != CfgInt(c, key)) ch.Add(new(key, ((int)val).ToString())); }

        if (!CfgWifi.IsOn && !CfgBle.IsOn) { ShowInfo("WLAN und Bluetooth können nicht beide aus sein.", InfoBarSeverity.Warning, "Bridge-Einstellungen"); return; }
        // Order matters: switch the new radio on before the other one off.
        if (CfgBle.IsOn) Bool("ble", true);
        if (CfgWifi.IsOn) Bool("wifi", true);
        Bool("ble", CfgBle.IsOn);
        Bool("wifi", CfgWifi.IsOn);
        ch = ch.DistinctBy(kv => kv.Key + kv.Value).ToList();
        Str("ble_name", CfgBleName.Text.Trim());
        Str("ssid", CfgSsid.Text.Trim());
        if (CfgPass.Password != "") ch.Add(new("pass", CfgPass.Password));
        else if (CfgSsid.Text.Trim() == "" && CfgBool(c, "pass_set")) ch.Add(new("pass", ""));
        Bool("ap", CfgAp.IsOn);
        Str("ap_ssid", CfgApSsid.Text.Trim());
        if (CfgApOpen.IsChecked == true) { if (CfgBool(c, "ap_pass_set")) ch.Add(new("ap_pass", "")); }
        else if (CfgApPass.Password != "") ch.Add(new("ap_pass", CfgApPass.Password));
        else if (!CfgBool(c, "ap_pass_set")) { ShowInfo("Bitte ein Passwort für das eigene Netz eingeben (8–63 Zeichen) oder „ohne Passwort“ ankreuzen.", InfoBarSeverity.Warning, "Bridge-Einstellungen"); return; }
        Str("host", CfgHost.Text.Trim());
        Int("tx_gap", CfgTxGap.Value);
        Int("baud", CfgBaud.Value);
        Int("midi_pin", CfgMidiPin.Value);

        int mode = _bridge is BleBridge ? ModeBle : _bridge is HttpBridge ? ModeWifi : ModeUsb;
        string? warn = mode == ModeBle && !CfgBle.IsOn ? "Du schaltest Bluetooth aus – die App ist gerade per Bluetooth verbunden. Danach erreichst du die Bridge nur noch per WLAN."
            : mode == ModeWifi && !CfgWifi.IsOn ? "Du schaltest WLAN aus – die App ist gerade per WLAN verbunden. Danach erreichst du die Bridge nur noch per Bluetooth."
            : mode == ModeWifi && ch.Any(kv => kv.Key is "ssid" or "pass" or "host" or "ap" or "ap_ssid" or "ap_pass") ? "Du änderst WLAN-Einstellungen, während die App per WLAN verbunden ist. Danach musst du die Bridge eventuell unter einer anderen Adresse neu verbinden."
            : null;
        if (ch.Count == 0) { if (!await ConfirmAsync("Bridge-Einstellungen", "Nichts geändert. Bridge trotzdem neu starten?", "Neu starten")) return; }
        else
        {
            string list = string.Join("\n", ch.Select(kv => "• " + kv.Key + (kv.Key.Contains("pass") ? (kv.Value == "" ? " (gelöscht)" : " (neu)") : " = " + kv.Value)));
            if (!await ConfirmAsync("Bridge-Einstellungen speichern", $"Diese Einstellungen werden gespeichert, danach startet die Bridge neu:\n\n{list}" + (warn != null ? "\n\n⚠ " + warn : ""), "Speichern")) return;
            try { await _bridge!.SetConfigAsync(ch); }
            catch (Exception ex) { ShowInfo(ex.Message, InfoBarSeverity.Error, "Bridge hat Einstellungen abgelehnt"); await ReloadCfgQuiet(); return; }
        }
        await RestartBridgeAsync();
    }

    private async Task ReloadCfgQuiet()
    {
        try { _cfg = await _bridge!.GetConfigAsync(); } catch { }
    }

    private async void CfgRestart_Click(object sender, RoutedEventArgs e)
    {
        if (!await EnsureBridgeAsync()) return;
        await RestartBridgeAsync();
    }

    private async Task RestartBridgeAsync()
    {
        _busy++;
        try { await RestartBridgeCoreAsync(); }
        finally { _busy--; }
    }

    private async Task RestartBridgeCoreAsync()
    {
        try { await _bridge!.RestartAsync(); }
        catch (Exception ex) { ShowInfo(ex.Message, InfoBarSeverity.Error, "Neustart"); return; }
        _bridge?.Dispose();
        _bridge = null;
        _cfg = null;
        CfgPanel.Visibility = Visibility.Collapsed;
        UpdateSceneButtons();
        ConnStatus.Text = "Bridge startet neu …";
        await Task.Delay(ConnMode.SelectedIndex == ModeWifi ? 8000 : 4000);
        if (await TryConnectAsync(true)) ShowInfo("Einstellungen gespeichert, Bridge neu gestartet und wieder verbunden.", InfoBarSeverity.Success);
        else ShowInfo("Die Bridge ist neu gestartet. Automatisch wiederverbinden hat nicht geklappt – bitte Verbindungsart/Adresse prüfen und „Verbinden“ drücken.", InfoBarSeverity.Warning);
    }

    // ----- diagnostics -----
    private async void Diagnose_Click(object sender, RoutedEventArgs e)
    {
        var sb = new StringBuilder();
        var ver = typeof(MainWindow).Assembly.GetName().Version;
        sb.AppendLine($"DC-192 Control {ver} · {Environment.OSVersion} · {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Verbindungsart: {(ConnMode.SelectedItem as string) ?? "?"} · gespeichert: Modus {_settings.Mode}, Port {_settings.Port}, Adresse {_settings.Host}, Bluetooth {_settings.BleName}");
        sb.AppendLine();
        if (_bridge is IBridge b)
        {
            sb.AppendLine($"== Bridge ({b.Description}) ==");
            try
            {
                var st = await b.GetStatusAsync();
                sb.AppendLine(st.Raw);
                sb.AppendLine($"Laufzeit {TimeSpan.FromSeconds(st.UptimeS):d\\.hh\\:mm\\:ss}, letzter Start: {st.Reset}, freier Speicher {st.Heap / 1024} KB");
            }
            catch (Exception ex) { sb.AppendLine("Status: " + ex.Message); }
            sb.AppendLine();
            sb.AppendLine("== Protokoll der Bridge ==");
            try { sb.AppendLine((await b.GetLogAsync()).TrimEnd()); }
            catch (Exception ex) { sb.AppendLine(ex.Message); }
        }
        else sb.AppendLine("== Bridge: nicht verbunden ==");
        sb.AppendLine();
        sb.AppendLine("== Protokoll dieser App ==");
        sb.AppendLine(_appLog.Count == 0 ? "(leer)" : string.Join("\n", _appLog));
        string text = sb.ToString();

        var box = new TextBox
        {
            Text = text, IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap,
            FontFamily = new FontFamily("Consolas"), FontSize = 12, Height = 460, Width = 760,
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(box, ScrollBarVisibility.Auto);
        ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Auto);
        var dlg = new ContentDialog
        {
            Title = "Diagnose", Content = box, PrimaryButtonText = "Kopieren", CloseButtonText = "Schließen",
            XamlRoot = Content.XamlRoot,
        };
        dlg.Resources["ContentDialogMaxWidth"] = 900.0;
        if (await dlg.ShowAsync() == ContentDialogResult.Primary)
        {
            var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
            dp.SetText(text);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
            ShowInfo("Diagnose in die Zwischenablage kopiert.", InfoBarSeverity.Success);
        }
    }

    private async void CfgScan_Click(object sender, RoutedEventArgs e)
    {
        if (!await EnsureBridgeAsync()) return;
        CfgScanButton.IsEnabled = false;
        var old = CfgScanButton.Content;
        CfgScanButton.Content = "Suche …";
        try
        {
            var nets = await _bridge!.ScanWifiAsync();
            var fly = new MenuFlyout();
            if (nets.Count == 0) fly.Items.Add(new MenuFlyoutItem { Text = "Keine 2,4-GHz-Netze gefunden", IsEnabled = false });
            foreach (var n in nets)
            {
                var item = new MenuFlyoutItem { Text = n.ToString() };
                item.Click += (_, _) => { CfgSsid.Text = n.Ssid; CfgPass.Focus(FocusState.Programmatic); };
                fly.Items.Add(item);
            }
            fly.ShowAt(CfgScanButton);
        }
        catch (Exception ex) { ShowInfo(ex.Message, InfoBarSeverity.Error, "Netze suchen"); }
        finally { CfgScanButton.IsEnabled = true; CfgScanButton.Content = old; }
    }

    // ===================== live control (MIDI) =====================
    private void BuildControlPage()
    {
        for (int i = 0; i < 30; i++) BankGrid.Children.Add(MakeNoteButton($"{i + 1}", Dc192Midi.Bank(i)));
        for (int i = 0; i < 8; i++) SceneGrid.Children.Add(MakeNoteButton($"{i + 1}", Dc192Midi.Scene(i)));
        for (int i = 0; i < 12; i++) ChaseGrid.Children.Add(MakeNoteButton($"{i + 1}", Dc192Midi.Chase(i)));
    }

    private Button MakeNoteButton(string text, int note)
    {
        var b = new Button { Content = text, Tag = note, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, Margin = new Thickness(2) };
        b.Click += async (_, _) => await SendNoteAsync(note);
        return b;
    }

    private async void Special_Click(object sender, RoutedEventArgs e) => await SendNoteAsync(int.Parse((string)((Button)sender).Tag));

    private async Task SendNoteAsync(int note)
    {
        int ch = Math.Clamp((int)MidiChannelBox.Value, 1, 16) - 1;
        if (_settings.MidiChannel != ch + 1) { _settings.MidiChannel = ch + 1; _settings.Save(); }
        try
        {
            if (MidiOutBox.SelectedItem as string == BridgeMidiName)
            {
                if (!await EnsureBridgeAsync()) return;
                await _bridge!.SendMidiAsync(Dc192Midi.NoteOn(ch, note).Concat(Dc192Midi.NoteOff(ch, note)).ToArray());
            }
            else
            {
                _midi.Send(Dc192Midi.NoteOn(ch, note));
                await Task.Delay(60);
                _midi.Send(Dc192Midi.NoteOff(ch, note));
            }
            Log($"→ {Dc192Midi.Describe(note)} (Note {note}, Kanal {ch + 1})");
        }
        catch (Exception ex) { Log("Fehler: " + ex.Message); }
    }

    private void Log(string s)
    {
        MidiLog.Items.Insert(0, $"{DateTime.Now:HH:mm:ss}  {s}");
        while (MidiLog.Items.Count > 200) MidiLog.Items.RemoveAt(MidiLog.Items.Count - 1);
    }

    private async void MidiRefresh_Click(object sender, RoutedEventArgs e) => await MidiRefreshAsync();

    private async Task MidiRefreshAsync()
    {
        try
        {
            _midiOuts = await WinMidi.OutputsAsync();
            _midiIns = await WinMidi.InputsAsync();
        }
        catch { }
        MidiOutBox.Items.Clear();
        MidiOutBox.Items.Add(BridgeMidiName);
        foreach (var o in _midiOuts) MidiOutBox.Items.Add(o.Name);
        MidiOutBox.SelectedItem = MidiOutBox.Items.Contains(_settings.MidiOut) ? _settings.MidiOut : BridgeMidiName;
        MidiInBox.Items.Clear();
        MidiInBox.Items.Add("(aus)");
        foreach (var i in _midiIns) MidiInBox.Items.Add(i.Name);
        var usb = _midiIns.FirstOrDefault(i => i.Name.Contains("USB MIDI") && !i.Name.Contains("MIDIOUT"));
        MidiInBox.SelectedItem = usb?.Name ?? "(aus)";
    }

    private async void MidiOutBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MidiOutBox.SelectedItem is not string name) return;
        _settings.MidiOut = name;
        _settings.Save();
        if (name == BridgeMidiName) return;
        var o = _midiOuts.FirstOrDefault(x => x.Name == name);
        if (o == null) return;
        try { await _midi.OpenOutAsync(o.Id); Log($"MIDI-Ausgang: {name}"); }
        catch (Exception ex) { Log("Fehler: " + ex.Message); }
    }

    private async void MidiInBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MidiInBox.SelectedItem is not string name) return;
        var i = _midiIns.FirstOrDefault(x => x.Name == name);
        if (i == null) return;
        try
        {
            await _midi.OpenInAsync(i.Id);
            _midi.MessageReceived -= OnMidiIn;
            _midi.MessageReceived += OnMidiIn;
            Log($"MIDI-Eingang: {name}");
        }
        catch (Exception ex) { Log("Fehler: " + ex.Message); }
    }

    private void OnMidiIn(byte[] m)
    {
        string text = m.Length >= 3 && (m[0] & 0xF0) == 0x90 && m[2] > 0
            ? $"← Pult: {Dc192Midi.Describe(m[1])} gedrückt (Kanal {(m[0] & 15) + 1})"
            : m.Length >= 3 && ((m[0] & 0xF0) == 0x80 || (m[0] & 0xF0) == 0x90) ? ""
            : "← " + Convert.ToHexString(m);
        if (text.Length > 0) DispatcherQueue.TryEnqueue(() => Log(text));
    }

    // ===================== navigation =====================
    private void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        var tag = (args.SelectedItem as NavigationViewItem)?.Tag as string;
        ScenesPage.Visibility = tag == "scenes" ? Visibility.Visible : Visibility.Collapsed;
        ControlPage.Visibility = tag == "control" ? Visibility.Visible : Visibility.Collapsed;
        ChasesPage.Visibility = tag == "chases" ? Visibility.Visible : Visibility.Collapsed;
        if (tag == "chases") RefreshChases();
        ConnectionPage.Visibility = tag == "connection" ? Visibility.Visible : Visibility.Collapsed;
        HelpPage.Visibility = tag == "help" ? Visibility.Visible : Visibility.Collapsed;
    }
}
