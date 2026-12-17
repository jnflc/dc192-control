using System;
using System.Collections.Generic;
using System.Linq;
using Dc192Control.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Dc192Control;

/// <summary>Undo for every edit, and the page "Alle Szenen" for working with several scenes at once.</summary>
public sealed partial class MainWindow
{
    // ===================== undo =====================
    /// <summary>State of the app at one point, with the scene that was open.</summary>
    private sealed record Step(byte[] Image, string Devices, int Bank, int Scene);

    private readonly List<Step> _undo = new(), _redo = new();
    private readonly List<(AppBarButton Undo, AppBarButton Redo)> _undoButtons = new();
    private Step? _state;   // as of the last edit
    private DateTime _lastEdit;
    private bool _restoring;

    /// <summary>The next edit becomes a step of its own, however quickly it follows the last one.</summary>
    private void NewUndoStep() => _lastEdit = default;

    /// <summary>Called after every edit. Edits in quick succession (dragging a slider) are one step.</summary>
    private void RecordEdit(bool devices = false)
    {
        if (_restoring) return;
        var now = new Step((byte[])_img.Data.Clone(), devices || _state == null ? Device.Export(_devices) : _state.Devices, _bank, _scene);
        if (_state != null)
        {
            if (_state.Devices == now.Devices && _state.Image.AsSpan().SequenceEqual(now.Image)) return;
            if ((DateTime.UtcNow - _lastEdit).TotalSeconds >= 1)
            {
                _undo.Add(_state with { Bank = _bank, Scene = _scene });
                if (_undo.Count > MaxUndo) _undo.RemoveAt(0);
                _redo.Clear();
            }
            _lastEdit = DateTime.UtcNow;
        }
        _state = now;
        UpdateUndoButtons();
    }

    private void ImageEdited()
    {
        _autosave.Start();
        RecordEdit();
        UpdateSyncState();
    }

    private void UpdateUndoButtons()
    {
        foreach (var (u, r) in _undoButtons) { u.IsEnabled = _undo.Count > 0; r.IsEnabled = _redo.Count > 0; }
    }

    private void Restore(List<Step> from, List<Step> to)
    {
        if (from.Count == 0 || _state == null || DialogOpen) return;
        var s = from[^1];
        from.RemoveAt(from.Count - 1);
        to.Add(_state with { Bank = s.Bank, Scene = s.Scene });
        int device = DeviceList.SelectedIndex;
        _restoring = true;
        try
        {
            _bank = s.Bank;
            _scene = s.Scene;
            BankBox.SelectedIndex = s.Bank;
            bool devices = s.Devices != _state.Devices;
            ReplaceImage(new Dc192Image(s.Image));
            if (devices)
            {
                ReplaceDevices(Device.ImportOrEmpty(s.Devices));
                RefreshDeviceList(_devices.ElementAtOrDefault(device));
            }
        }
        finally { _restoring = false; }
        _state = s;
        NewUndoStep();
        Info.IsOpen = false;
        UpdateUndoButtons();
        if (OverviewPage.Visibility == Visibility.Visible) RefreshOverview();
    }

    private void Undo() => Restore(_undo, _redo);
    private void Redo() => Restore(_redo, _undo);

    private bool DialogOpen => VisualTreeHelper.GetOpenPopupsForXamlRoot(Content.XamlRoot).Any(p => p.Child is ContentDialog);

    private void BuildShortcuts()
    {
        void Add(UIElement on, VirtualKey key, VirtualKeyModifiers mod, Action action)
        {
            var k = new KeyboardAccelerator { Key = key, Modifiers = mod };
            k.Invoked += (_, a) =>
            {
                // Text fields keep their own undo, copy and delete.
                if (DialogOpen || FocusManager.GetFocusedElement(Content.XamlRoot) is TextBox or PasswordBox) return;
                if (on != Content && on.Visibility != Visibility.Visible) return;
                a.Handled = true;
                action();
            };
            on.KeyboardAccelerators.Add(k);
            on.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        }
        Add(Content, VirtualKey.Z, VirtualKeyModifiers.Control, Undo);
        Add(Content, VirtualKey.Y, VirtualKeyModifiers.Control, Redo);
        Add(OverviewPage, VirtualKey.Delete, VirtualKeyModifiers.None, () => { if (_selecting) ClearScenes(Selected); });
        Add(OverviewPage, VirtualKey.C, VirtualKeyModifiers.Control, () => { if (_selecting) CopyScenes(Selected); });
        Add(OverviewPage, VirtualKey.V, VirtualKeyModifiers.Control, () => { if (_clip.Count > 0) SetOverviewMode(placing: true); });
        Add(OverviewPage, VirtualKey.A, VirtualKeyModifiers.Control, () => SelectScenes(Recorded));
        Add(OverviewPage, VirtualKey.Escape, VirtualKeyModifiers.None, () => SetOverviewMode());
        BuildListShortcuts(Add);
    }

    // ===================== one or several scenes =====================
    /// <summary>Copied scenes in order; null stands for an empty one.</summary>
    private List<byte[]?> _clip = new();

    private List<int> Recorded => Enumerable.Range(0, Dc192Image.SceneCount).Where(_img.IsRecorded).ToList();
    private static string Scenes(int n) => n == 1 ? "1 Szene" : $"{n} Szenen";

    /// <summary>Makes several changes one undo step and refreshes what shows them.</summary>
    private void EditScenes(Action<Dc192Image> edit)
    {
        var img = new Dc192Image(_img.Data);
        edit(img);
        NewUndoStep();
        ReplaceImage(img);
        if (OverviewPage.Visibility == Visibility.Visible) RefreshOverview();
    }

    private void ClearScenes(IReadOnlyList<int> list)
    {
        var rec = list.Where(_img.IsRecorded).ToList();
        if (rec.Count == 0) return;
        var used = Enumerable.Range(0, Dc192Image.Chases).Where(c => _img.ChaseSteps(c).Intersect(rec).Any()).Select(c => $"{c + 1}").ToList();
        EditScenes(img => rec.ForEach(img.EraseScene));
        SetOverviewMode();
        ShowInfo((rec.Count == 1 ? Dc192Image.SceneName(rec[0]) : Scenes(rec.Count)) + " geleert." +
                 (used.Count > 0 ? $" Noch verwendet in Chase {string.Join(", ", used)}." : ""), InfoBarSeverity.Success, undo: true);
    }

    private void DarkenScene(int s)
    {
        EditScenes(img => img.ClearScene(s));
        ShowInfo($"{Dc192Image.SceneName(s)}: alle Kanäle stehen auf 0.", InfoBarSeverity.Success, undo: true);
    }

    private void CopyScenes(IReadOnlyList<int> list)
    {
        if (list.Count == 0) return;
        _clip = list.OrderBy(s => s).Select(s => _img.IsRecorded(s) ? _img.GetScene(s) : null).ToList();
        if (OverviewPage.Visibility == Visibility.Visible) { SetOverviewMode(placing: true); return; }   // the next click says where
        UpdateSceneActions();
        ShowInfo($"{Dc192Image.SceneName(list[0])} kopiert. Wähle eine andere Szene und klicke auf „Einfügen“.", InfoBarSeverity.Informational);
    }

    /// <summary>Pastes the copied scenes one after another, beginning at <paramref name="start"/>.</summary>
    private void PasteScenes(int start)
    {
        var fit = _clip.Take(Dc192Image.SceneCount - start).ToList();
        if (fit.Count == 0) return;
        int over = Enumerable.Range(start, fit.Count).Count(_img.IsRecorded);
        EditScenes(img =>
        {
            for (int i = 0; i < fit.Count; i++)
                if (fit[i] is { } v) img.SetScene(start + i, v); else img.EraseScene(start + i);
        });
        SetOverviewMode();
        ShowInfo((fit.Count == 1 ? $"In {Dc192Image.SceneName(start)} eingefügt." : $"{Scenes(fit.Count)} ab {Dc192Image.SceneName(start)} eingefügt.") +
                 (over > 0 ? $" Dabei {(over == 1 ? "wurde 1 belegte Szene" : $"wurden {over} belegte Szenen")} überschrieben." : "") +
                 (fit.Count < _clip.Count ? $" Für die übrigen {_clip.Count - fit.Count} war dahinter kein Platz." : ""), InfoBarSeverity.Success, undo: true);
    }

    private void AppendToChase(int chase, IReadOnlyList<int> scenes)
    {
        var steps = _img.ChaseSteps(chase);
        var fit = scenes.Take(Dc192Image.MaxChaseSteps - steps.Count).ToList();
        if (fit.Count == 0) { ShowInfo("Ein Chase hat höchstens 240 Steps.", InfoBarSeverity.Warning); return; }
        steps.AddRange(fit);
        EditScenes(img => img.SetChaseSteps(chase, steps));
        SetOverviewMode();
        ShowInfo($"{Scenes(fit.Count)} zu Chase {chase + 1} hinzugefügt." + (fit.Count < scenes.Count ? " Mehr als 240 Steps passen nicht hinein." : ""), InfoBarSeverity.Success, undo: true);
    }

    /// <summary>Right click on a scene, on the page "Szenen" as well as in the overview.</summary>
    private MenuFlyout SceneMenu(Func<int> scene, bool open)
    {
        var m = new MenuFlyout();
        void Fill()
        {
            int s = scene();
            bool rec = _img.IsRecorded(s);
            m.Items.Clear();
            void Item(string text, bool enabled, Action run)
            {
                var it = new MenuFlyoutItem { Text = text, IsEnabled = enabled };
                it.Click += (_, _) => run();
                m.Items.Add(it);
            }
            if (open) Item("Bearbeiten", true, () => OpenScene(s));
            Item("Kopieren", rec, () => CopyScenes(new[] { s }));
            Item(_clip.Count > 1 ? $"{Scenes(_clip.Count)} ab hier einfügen" : "Einfügen", _clip.Count > 0, () => PasteScenes(s));
            if (open) Item("Auswählen", true, () => SelectScenes(_selection.Append(s)));
            Item("Alle Kanäle auf 0", true, () => DarkenScene(s));
            Item("Leeren", rec, () => ClearScenes(new[] { s }));
        }
        m.Items.Add(new MenuFlyoutItem { Text = "Kopieren" });   // an empty menu would not open at all
        m.Opening += (_, _) => Fill();
        return m;
    }

    // ===================== number and colours of a scene =====================
    private List<Windows.UI.Color> PreviewColors(int index, int limit = 4)
    {
        var scene = _img.GetScene(index);
        var l = new List<Windows.UI.Color>();
        foreach (var d in _devices.Where(d => FixtureProfile.HasColor(d.Roles)).OrderBy(d => d.Address))
        {
            double dim = FixtureProfile.GetDimmer(scene, d.Base, d.Roles);
            foreach (var seg in FixtureProfile.Segments(d.Roles))
            {
                if (l.Count == limit) return l;
                var (r, g, b) = FixtureProfile.GetColor(scene, d.Base, d.Roles, seg);
                l.Add(Windows.UI.Color.FromArgb(255, (byte)(r * dim), (byte)(g * dim), (byte)(b * dim)));
            }
        }
        return l;
    }

    private static StackPanel ColorChips(IEnumerable<Windows.UI.Color> colors)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        foreach (var c in colors)
            row.Children.Add(new Border
            {
                Width = 10, Height = 10, CornerRadius = new CornerRadius(2), BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(120, 128, 128, 128)), Background = new SolidColorBrush(c)
            });
        return row;
    }

    /// <summary>Puts number and colours on a scene button, so that a scene can be found without opening it.</summary>
    private void ShowScene(ContentControl button, int index, bool bankInName = true)
    {
        bool rec = _img.IsRecorded(index);
        int number = index % Dc192Image.ScenesPerBank + 1;
        var body = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center };
        body.Children.Add(new TextBlock { Text = $"{number}", HorizontalAlignment = HorizontalAlignment.Center });
        if (rec) body.Children.Add(ColorChips(PreviewColors(index)));
        else body.Children.Add(new TextBlock { Text = "leer", FontSize = 10, Opacity = 0.7, HorizontalAlignment = HorizontalAlignment.Center });
        button.Content = body;
        AutomationProperties.SetName(button, (bankInName ? Dc192Image.SceneName(index) : $"Szene {number}") + (rec ? "" : ", leer"));
    }

    // ===================== page "Alle Szenen" =====================
    // Works like on the iPad: a click opens a scene; "Auswählen" turns clicks into a selection; after copying, the next click says where.
    private ToggleButton[]? _tiles;
    private readonly List<(TextBlock Label, CheckBox Check)> _bankHeads = new();
    private readonly HashSet<int> _selection = new();
    private bool _selecting, _placing;
    private int? _anchor;   // where Shift+click starts

    private List<int> Selected => _selection.OrderBy(s => s).ToList();

    private void ShowOverview(bool show)
    {
        OverviewPage.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        ScenesPage.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        if (!show) return;
        if (_tiles == null) BuildOverview();
        SetOverviewMode();
        RefreshOverview();
        int bank = _bank;
        DispatcherQueue.TryEnqueue(() => ((FrameworkElement)OverviewRows.Children[bank]).StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false }));
    }

    private void Overview_Click(object sender, RoutedEventArgs e) => ShowOverview(true);
    private void OverviewBack_Click(object sender, RoutedEventArgs e) => ShowOverview(false);

    // Dragging with the mouse selects everything between the first and the current scene, like two fingers on the iPad.
    // Starting on a selected scene takes scenes out instead.
    private const double OverviewLabel = 92, OverviewGap = 6, OverviewTile = 50;
    private int? _dragStart;
    private bool _dragging;
    private HashSet<int> _dragBefore = new();
    private double _dragX, _dragY;   // in the visible part, because the page may scroll under a resting mouse
    private DispatcherTimer? _dragScroll;

    private int SceneAt(double x, double y)
    {
        double left = OverviewLabel + OverviewGap, width = (OverviewRows.ActualWidth - left + OverviewGap) / Dc192Image.ScenesPerBank;
        int Cell(double v, int n) => Math.Clamp((int)Math.Floor(v), 0, n - 1);
        return Dc192Image.SceneIndex(Cell((y + OverviewGap / 2) / (OverviewTile + OverviewGap), Dc192Image.Banks),
                                     Cell((x - left + OverviewGap / 2) / width, Dc192Image.ScenesPerBank));
    }

    private static bool IsTouch(PointerRoutedEventArgs e) => e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Touch;

    /// <summary>Touch screen: one finger scrolls, two fingers select.</summary>
    private readonly Dictionary<uint, (Pointer Pointer, Windows.Foundation.Point At)> _fingers = new();
    private bool _twoFingers;
    private double _restX, _restY;   // from the remaining finger to the middle, if the system has taken the other one

    private void BuildOverviewTouch()
    {
        void Middle()
        {
            bool both = _fingers.Count > 1;
            _dragX = _fingers.Values.Average(f => f.At.X) + (both ? 0 : _restX);
            _dragY = _fingers.Values.Average(f => f.At.Y) + (both ? 0 : _restY);
        }
        void Up(PointerRoutedEventArgs e)
        {
            if (!_fingers.Remove(e.Pointer.PointerId) || !_twoFingers) return;
            _twoFingers = false;
            EndDrag();
            OverviewRows.ReleasePointerCaptures();
        }
        // The system may take a finger for scrolling although the page has captured it. The other one goes on selecting.
        void Taken(PointerRoutedEventArgs e)
        {
            if (!_twoFingers || _fingers.Count < 2 || !_fingers.ContainsKey(e.Pointer.PointerId)) { Up(e); return; }
            _fingers.Remove(e.Pointer.PointerId);
            var left = _fingers.Values.First().At;
            (_restX, _restY) = (_dragX - left.X, _dragY - left.Y);
            OverviewRows.CancelDirectManipulations();
        }
        OverviewRows.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            if (!IsTouch(e) || _placing || _twoFingers) return;
            _fingers[e.Pointer.PointerId] = (e.Pointer, e.GetCurrentPoint(OverviewScroll).Position);
            if (_fingers.Count != 2) return;
            _twoFingers = true;
            OverviewRows.CancelDirectManipulations();   // no scrolling with two fingers; the second one is only known to the system after this event
            DispatcherQueue.TryEnqueue(() => { if (_twoFingers) OverviewRows.CancelDirectManipulations(); });
            foreach (var f in _fingers.Values.ToList()) OverviewRows.CapturePointer(f.Pointer);   // and no click on the tiles
            Middle();
            var at = OverviewScroll.TransformToVisual(OverviewRows).TransformPoint(new Windows.Foundation.Point(_dragX, _dragY));
            _dragStart = SceneAt(at.X, at.Y);
        }), true);
        OverviewRows.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_, e) =>
        {
            if (!_fingers.TryGetValue(e.Pointer.PointerId, out var f)) return;
            _fingers[e.Pointer.PointerId] = (f.Pointer, e.GetCurrentPoint(OverviewScroll).Position);
            if (!_twoFingers) return;
            if (!_dragging) OverviewRows.CancelDirectManipulations();
            Middle();
            DragSelect();
        }), true);
        OverviewRows.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, e) =>
        {
            if (_twoFingers && _fingers.TryGetValue(e.Pointer.PointerId, out var f))
            {
                _fingers[e.Pointer.PointerId] = (f.Pointer, e.GetCurrentPoint(OverviewScroll).Position);
                Middle();
                DragSelect();
            }
            Up(e);
        }), true);
        OverviewRows.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler((_, e) => Taken(e)), true);
        // A tile loses the finger when the page takes it over for selecting; that is not the end.
        OverviewRows.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, e) => { if (!_twoFingers || ReferenceEquals(e.OriginalSource, OverviewRows)) Taken(e); }), true);
    }

    private void BuildOverviewDrag()
    {
        BuildOverviewTouch();
        // A quick drag may report nothing between start and end, so the end counts too.
        void Release(PointerRoutedEventArgs e)
        {
            if (_dragStart == null || IsTouch(e)) return;
            var p = e.GetCurrentPoint(OverviewScroll).Position;
            (_dragX, _dragY) = (p.X, p.Y);
            DragSelect();
            EndDrag();
        }
        // The tiles handle the pointer themselves, so listen to handled events too.
        OverviewRows.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            var p = e.GetCurrentPoint(OverviewRows);
            if (_placing || IsTouch(e) || !p.Properties.IsLeftButtonPressed || p.Position.X < OverviewLabel) return;
            _dragStart = SceneAt(p.Position.X, p.Position.Y);
        }), true);
        OverviewRows.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_, e) =>
        {
            if (_dragStart == null || IsTouch(e)) return;
            var p = e.GetCurrentPoint(OverviewScroll);
            if (!p.Properties.IsLeftButtonPressed) { Release(e); return; }
            (_dragX, _dragY) = (p.Position.X, p.Position.Y);
            DragSelect();
        }), true);
        OverviewRows.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, e) => Release(e)), true);
        OverviewRows.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, e) => Release(e)), true);
    }

    private void DragSelect()
    {
        if (_dragStart is not int start) return;
        var at = OverviewScroll.TransformToVisual(OverviewRows).TransformPoint(new Windows.Foundation.Point(_dragX, _dragY));
        int end = SceneAt(at.X, at.Y);
        if (!_dragging)
        {
            if (end == start) return;   // still a click
            _dragging = true;
            _dragBefore = new HashSet<int>(_selection);
            if (_dragScroll == null)
            {
                _dragScroll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
                _dragScroll.Tick += (_, _) => DragScroll();
            }
            _dragScroll.Start();
        }
        var range = Enumerable.Range(Math.Min(start, end), Math.Abs(end - start) + 1);
        var now = (_dragBefore.Contains(start) ? _dragBefore.Except(range) : _dragBefore.Union(range)).ToHashSet();
        if (!_selecting || !now.SetEquals(_selection)) SelectScenes(now);
    }

    /// <summary>Near the upper or lower edge the page scrolls along.</summary>
    private void DragScroll()
    {
        const double edge = 40;
        double push = _dragY < edge ? _dragY - edge : Math.Max(0, _dragY - OverviewScroll.ViewportHeight + edge);
        if (push == 0) return;
        OverviewScroll.ChangeView(null, OverviewScroll.VerticalOffset + Math.Clamp(push / edge, -1, 1) * 16, null, true);
        DragSelect();
    }

    private void EndDrag()
    {
        _dragStart = null;
        _dragScroll?.Stop();
        // The tile under the mouse may still report a click for this release.
        if (_dragging) DispatcherQueue.TryEnqueue(() => _dragging = false);
    }

    private void BuildOverview()
    {
        BuildOverviewDrag();
        _tiles = new ToggleButton[Dc192Image.SceneCount];
        for (int b = 0; b < Dc192Image.Banks; b++)
        {
            int bank = b;
            var row = new Grid { ColumnSpacing = OverviewGap, Height = OverviewTile };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(OverviewLabel) });
            var label = new TextBlock { Text = $"Bank {b + 1}", VerticalAlignment = VerticalAlignment.Center };
            var all = new CheckBox { Content = $"Bank {b + 1}", MinWidth = 0, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
            _bankHeads.Add((label, all));
            row.Children.Add(label);
            ToolTipService.SetToolTip(all, "Ganze Bank auswählen");
            AutomationProperties.SetName(all, $"Ganze Bank {b + 1} auswählen");
            all.Click += (_, _) =>
            {
                var l = Enumerable.Range(Dc192Image.SceneIndex(bank, 0), Dc192Image.ScenesPerBank).ToList();
                SelectScenes(l.All(_selection.Contains) ? _selection.Except(l) : _selection.Union(l));
            };
            row.Children.Add(all);
            for (int s = 0; s < Dc192Image.ScenesPerBank; s++)
            {
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                int index = Dc192Image.SceneIndex(b, s);
                var t = new ToggleButton { Height = OverviewTile, Padding = new Thickness(4, 4, 4, 6), HorizontalAlignment = HorizontalAlignment.Stretch, ContextFlyout = SceneMenu(() => index, true) };
                t.Click += (_, _) => TileClicked(index);
                Grid.SetColumn(t, s + 1);
                row.Children.Add(t);
                _tiles[index] = t;
            }
            OverviewRows.Children.Add(row);
        }
        for (int c = 0; c < Dc192Image.Chases; c++)
        {
            int chase = c;
            var it = new MenuFlyoutItem { Text = $"Chase {c + 1}" };
            it.Click += (_, _) => AppendToChase(chase, Selected);
            OverviewChases.Items.Add(it);
        }
        OverviewChases.Opening += (_, _) =>
        {
            for (int c = 0; c < Dc192Image.Chases; c++) ((MenuFlyoutItem)OverviewChases.Items[c]).Text = $"Chase {c + 1} · {ChaseSummary(_img, c)}";
        };
    }

    private void RefreshOverview()
    {
        if (_tiles == null) return;
        for (int s = 0; s < _tiles.Length; s++) ShowScene(_tiles[s], s);
        UpdateSceneActions();
    }

    private void TileClicked(int s)
    {
        // With the mouse, the tile reports the click before the page hears where the button was released: it may still be a quick drag.
        if (_dragStart != null) DispatcherQueue.TryEnqueue(() => TileChosen(s)); else TileChosen(s);
    }

    private void TileChosen(int s)
    {
        if (_dragging) { UpdateSceneActions(); return; }   // the end of a drag; the tile has switched itself
        static bool Down(VirtualKey k) => Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(k).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (_placing) PasteScenes(s);
        else if (Down(VirtualKey.Shift))
        {
            int from = _anchor ?? SceneIdx;   // the scene clicked last, at first the open one
            SelectScenes(_selection.Union(Enumerable.Range(Math.Min(from, s), Math.Abs(s - from) + 1)));
            _anchor = from;
        }
        else if (_selecting || Down(VirtualKey.Control))
        {
            SelectScenes(_selection.Contains(s) ? _selection.Where(x => x != s) : _selection.Append(s));
            _anchor = s;
        }
        else OpenScene(s);
    }

    /// <summary>Without arguments: back to the state in which a click opens a scene.</summary>
    private void SetOverviewMode(bool selecting = false, bool placing = false)
    {
        _selecting = selecting;
        _placing = placing;
        if (!selecting) { _selection.Clear(); _anchor = null; }
        UpdateSceneActions();
    }

    private void SelectScenes(IEnumerable<int> list)
    {
        var l = list.ToList();
        _selection.Clear();
        _selection.UnionWith(l);
        SetOverviewMode(selecting: true);
    }

    private void OpenScene(int s)
    {
        _bank = s / Dc192Image.ScenesPerBank;
        _scene = s % Dc192Image.ScenesPerBank;
        BankBox.SelectedIndex = _bank;
        LoadScene();
        var page = Nav.MenuItems.OfType<NavigationViewItem>().First(i => (string)i.Tag == "scenes");
        if (ReferenceEquals(Nav.SelectedItem, page)) ShowOverview(false); else Nav.SelectedItem = page;
    }

    /// <summary>Buttons that act on the open scene or on the selected ones.</summary>
    private void UpdateSceneActions()
    {
        bool rec = _img.IsRecorded(SceneIdx);
        CopyButton.IsEnabled = ClearButton.IsEnabled = rec;
        PasteButton.IsEnabled = _clip.Count > 0;
        PasteButton.Content = _clip.Count > 1 ? $"{_clip.Count} einfügen" : "Einfügen";
        if (_tiles == null) return;

        int n = _selection.Count;
        OverviewActions.Visibility = Show(_selecting);
        OverviewCopy.IsEnabled = OverviewChase.IsEnabled = n > 0;
        OverviewColor.IsEnabled = n > 0 && _devices.Any(d => FixtureProfile.HasColor(d.Roles));
        OverviewClear.IsEnabled = _selection.Any(_img.IsRecorded);
        OverviewAll.Visibility = Show(_selecting && n == 0);
        OverviewNone.Visibility = Show(_selecting && n > 0);
        OverviewMode.Content = _placing ? "Abbrechen" : _selecting ? "Fertig" : "Auswählen";
        OverviewHint.Text = _placing ? (_clip.Count == 1 ? "Klicke auf die Szene, in die die Kopie soll." : $"Klicke auf die Szene, ab der die {_clip.Count} Szenen eingefügt werden.")
            : !_selecting ? "Klicken öffnet eine Szene. Mit gedrückter Maustaste ziehen wählt mehrere aus."
            : n == 0 ? "Szenen oder ganze Bänke anklicken" : $"{n} ausgewählt";
        OverviewHint.FontWeight = _placing ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
        for (int s = 0; s < _tiles.Length; s++) _tiles[s].IsChecked = _selecting ? _selection.Contains(s) : !_placing && s == SceneIdx;
        for (int b = 0; b < _bankHeads.Count; b++)
        {
            _bankHeads[b].Label.Visibility = Show(!_selecting);
            _bankHeads[b].Check.Visibility = Show(_selecting);
            _bankHeads[b].Check.IsChecked = Enumerable.Range(Dc192Image.SceneIndex(b, 0), Dc192Image.ScenesPerBank).All(_selection.Contains);
        }

        static Visibility Show(bool on) => on ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OverviewMode_Click(object sender, RoutedEventArgs e) => SetOverviewMode(selecting: !_selecting && !_placing);
    private void OverviewCopy_Click(object sender, RoutedEventArgs e) => CopyScenes(Selected);
    private void OverviewClear_Click(object sender, RoutedEventArgs e) => ClearScenes(Selected);
    private void OverviewAll_Click(object sender, RoutedEventArgs e) => SelectScenes(Recorded);
    private void OverviewNone_Click(object sender, RoutedEventArgs e) => SelectScenes(Array.Empty<int>());

    private void Copy_Click(object sender, RoutedEventArgs e) => CopyScenes(new[] { SceneIdx });
    private void Paste_Click(object sender, RoutedEventArgs e) => PasteScenes(SceneIdx);
    private void Clear_Click(object sender, RoutedEventArgs e) => ClearScenes(new[] { SceneIdx });

    // ===================== scenes to click on the chase page =====================
    private readonly Button?[] _chaseTiles = new Button?[Dc192Image.ScenesPerBank];

    private void BuildChaseTiles()
    {
        for (int s = 0; s < _chaseTiles.Length; s++)
        {
            int scene = s;
            var b = new Button { Height = 52, Padding = new Thickness(4, 4, 4, 6), HorizontalAlignment = HorizontalAlignment.Stretch };
            b.Click += (_, _) => InsertSteps(new[] { Dc192Image.SceneIndex(Math.Max(0, ChaseBankBox.SelectedIndex), scene) });
            ChaseTiles.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(b, s);
            ChaseTiles.Children.Add(b);
            _chaseTiles[s] = b;
        }
    }

    private void RefreshChaseTiles()
    {
        for (int s = 0; s < _chaseTiles.Length; s++)
            if (_chaseTiles[s] is { } b) ShowScene(b, Dc192Image.SceneIndex(Math.Max(0, ChaseBankBox.SelectedIndex), s));
    }

    private void ChaseBankBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshChaseTiles();
}
