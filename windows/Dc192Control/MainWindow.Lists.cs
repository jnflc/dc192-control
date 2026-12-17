using System;
using System.Collections.Generic;
using System.Linq;
using Dc192Control.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Dc192Control;

/// <summary>Several chases, devices or chase steps at once, the same way as on the page "Alle Szenen":
/// Ctrl+click and Shift+click, or "Auswählen" for touch; Delete, Ctrl+A and Esc.</summary>
public sealed partial class MainWindow
{
    private static List<int> Picked(ListViewBase l)
        => l.SelectedRanges.SelectMany(r => Enumerable.Range(r.FirstIndex, (int)r.Length)).OrderBy(i => i).ToList();

    /// <summary>"Auswählen" shows check boxes, so that touch can pick several; the selection stays.</summary>
    private static void SetPickMode(ListViewBase l, ToggleButton t, bool on, Action<bool> guard)
    {
        t.IsChecked = on;
        var keep = Picked(l);
        guard(true);
        l.SelectionMode = on ? ListViewSelectionMode.Multiple : ListViewSelectionMode.Extended;
        if (!on && keep.Count > 1) keep = keep.Take(1).ToList();
        foreach (int i in keep) l.SelectRange(new Microsoft.UI.Xaml.Data.ItemIndexRange(i, 1));
        guard(false);
    }

    private void ChaseSelectToggle_Click(object sender, RoutedEventArgs e)
    {
        SetPickMode(ChaseListView, ChaseSelectToggle, ChaseSelectToggle.IsChecked == true, g => _chaseUpdating = g);
        ChaseListView_SelectionChanged(ChaseListView, null!);
    }

    private void DevSelectToggle_Click(object sender, RoutedEventArgs e)
    {
        SetPickMode(DeviceList, DevSelectToggle, DevSelectToggle.IsChecked == true, g => _devUpdating = g);
        DeviceList_SelectionChanged(DeviceList, null!);
    }

    private void StepSelectToggle_Click(object sender, RoutedEventArgs e)
    {
        SetPickMode(ChaseStepsView, StepSelectToggle, StepSelectToggle.IsChecked == true, g => _chaseUpdating = g);
        UpdateChaseButtons();
    }

    private void ChaseMultiNone_Click(object sender, RoutedEventArgs e)
    {
        SetPickMode(ChaseListView, ChaseSelectToggle, false, g => _chaseUpdating = g);
        ChaseListView_SelectionChanged(ChaseListView, null!);
    }

    private void DevMultiNone_Click(object sender, RoutedEventArgs e)
    {
        SetPickMode(DeviceList, DevSelectToggle, false, g => _devUpdating = g);
        DeviceList_SelectionChanged(DeviceList, null!);
    }

    private void ChaseMultiClear_Click(object sender, RoutedEventArgs e) => ClearChases(Picked(ChaseListView));

    private void ClearChases(IReadOnlyList<int> list)
    {
        var full = list.Where(c => _img.ChaseSteps(c).Count > 0).ToList();
        if (full.Count == 0) { ShowInfo(list.Count == 1 ? "Der Chase ist schon leer." : "Die Chases sind schon leer.", InfoBarSeverity.Informational); return; }
        EditScenes(img => { foreach (int c in full) img.SetChaseSteps(c, new List<int>()); });
        ShowInfo((full.Count == 1 ? $"Chase {full[0] + 1} geleert." : $"{full.Count} Chases geleert.") + " Die Szenen selbst bleiben erhalten.", InfoBarSeverity.Success, undo: true);
    }

    private void DevMultiDelete_Click(object sender, RoutedEventArgs e) => DeleteDevices(Picked(DeviceList));

    private bool FocusIn(DependencyObject list)
    {
        for (var f = FocusManager.GetFocusedElement(Content.XamlRoot) as DependencyObject; f != null; f = VisualTreeHelper.GetParent(f))
            if (f == list) return true;
        return false;
    }

    private void BuildListShortcuts(Action<UIElement, VirtualKey, VirtualKeyModifiers, Action> add)
    {
        add(ChasesPage, VirtualKey.Delete, VirtualKeyModifiers.None, () =>
        {
            if (FocusIn(ChaseStepsView)) ChaseRemove_Click(this, new RoutedEventArgs());
            else if (FocusIn(ChaseListView)) ClearChases(Picked(ChaseListView));
        });
        add(ChasesPage, VirtualKey.Escape, VirtualKeyModifiers.None, () =>
        {
            SetPickMode(ChaseStepsView, StepSelectToggle, false, g => _chaseUpdating = g);
            UpdateChaseButtons();
            ChaseMultiNone_Click(this, new RoutedEventArgs());
        });
        add(DevicesPage, VirtualKey.Delete, VirtualKeyModifiers.None, () => { if (FocusIn(DeviceList)) DeleteDevices(Picked(DeviceList)); });
        add(DevicesPage, VirtualKey.Escape, VirtualKeyModifiers.None, () => DevMultiNone_Click(this, new RoutedEventArgs()));
    }
}
