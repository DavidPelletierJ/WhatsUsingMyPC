using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;

namespace BloatwareScan;

public sealed class UsedRow(Used used) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public Used Used { get; private set; } = used;
    public void Update(Used used) { Used = used; PropertyChanged?.Invoke(this, new("")); }

    public string Name => Used.Name;
    public string Maker => Used.App?.Publisher is { Length: > 0 } p ? p : Used.IsWindows ? "Microsoft" : Used.Programs == 0 ? "Not running" : Used.Programs == 1 ? "1 program" : $"{Used.Programs} programs";
    public long Memory => Used.Memory;
    public double CpuAverage => Used.CpuAverage;
    public string MemoryText => Used.Programs == 0 ? "0 MB" : Row.Format(Used.Memory);
    public string CpuText => Percent(Used.CpuAverage);
    public string State => Used.IsWindows ? "Part of Windows" : Used.Programs == 0 ? "Closed" : Used.HasWindow ? "Window open" : "In background";
    public string Spoken => $"{Name}, memory {MemoryText}, average processor {CpuText}, {State}";
    public static string Percent(double p) => p >= 10 ? $"{p:0}%" : p >= 0.05 ? $"{p:0.0}%" : p > 0 ? "Under 0.1%" : "0%";
}

// The Activity tab: what each app is using right now and since the window opened.
public partial class MainWindow
{
    private ActivityWatcher? _watcher;
    private ActivityResult? _now;
    private readonly ObservableCollection<UsedRow> _usedRows = [];
    private ICollectionView? _usedView;
    private int _ticks;

    private async void Watch(List<AppEntry> apps)
    {
        if (_watcher is not null) { _watcher.Use(apps); return; }
        _watcher = new(apps);
        _usedView = CollectionViewSource.GetDefaultView(_usedRows);
        _usedView.Filter = o => Find.Text.Trim() is var q && (q.Length == 0 || ((UsedRow)o).Name.Contains(q, StringComparison.OrdinalIgnoreCase));
        _usedView.SortDescriptions.Add(new("Memory", ListSortDirection.Descending));
        UsedList.ItemsSource = _usedView;
        while (!_closed)
        {
            try { _now = await Task.Run(_watcher.Sample); ShowActivity(); }
            catch (Exception x) { ActivityIntro.Text = $"The recording stopped. Nothing was changed. What went wrong: {x.Message}"; return; }
            await Task.Delay(2000);
        }
    }

    private void ShowActivity()
    {
        if (_now is null || _closed || TActivity.IsChecked != true || WindowState == WindowState.Minimized) return;
        var rows = _usedRows.ToDictionary(r => r.Used.Key);
        var here = _now.Apps.Select(u => u.Key).ToHashSet();
        foreach (var old in _usedRows.Where(r => !here.Contains(r.Used.Key)).ToList()) _usedRows.Remove(old);
        var added = false;
        foreach (var u in _now.Apps)
            if (rows.TryGetValue(u.Key, out var row)) row.Update(u);
            else { _usedRows.Add(new(u)); added = true; }
        // Rows only change places now and then, and never while someone is using the list.
        if (added || _ticks++ % 5 == 0 && !UsedList.IsMouseOver && !UsedList.IsKeyboardFocusWithin) _usedView!.Refresh();
        if (UsedList.SelectedItem is null && !_usedView!.IsEmpty) UsedList.SelectedIndex = 0;
        UsedEmpty.Visibility = _usedView!.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        UsedDetails.Visibility = _usedView.IsEmpty ? Visibility.Hidden : Visibility.Visible;
        Heads();
        ActivityIntro.Text = $"Watching for {Length(_now.Seconds)}. Use your PC as you normally would, then come back. It records only while this window is open and saves nothing.";
        ShowUsed();
    }

    private void OnPickUsed(object sender, SelectionChangedEventArgs e) => ShowUsed();

    private void ShowUsed()
    {
        if (UsedList.SelectedItem is not UsedRow r || _now is null || _watcher is null) return;
        var u = r.Used;
        UsedName.Text = u.Name;
        UsedState.Text = r.State + (u.Programs > 1 ? $", {u.Programs} programs" : "");
        UsedNote.Text = Note(u);
        UsedCpu.Text = $"{UsedRow.Percent(u.CpuAverage)} on average, {UsedRow.Percent(u.CpuPeak)} at most";
        UsedMemory.Text = $"{Row.Format((long)u.MemoryAverage)} on average, {Row.Format(u.MemoryPeak)} at most";
        var history = _watcher.History(u.Key);
        double to = _now.Seconds, from = Math.Max(0, to - ActivityWatcher.Window);
        history = [.. history.Where(m => m.At >= from)];
        var cpuMax = new double[] { 1, 2, 5, 10, 20, 50, 100 }.First(m => m >= 100 || m >= history.Select(x => x.Cpu).DefaultIfEmpty().Max());
        var memoryMax = new double[] { 10, 20, 50, 100, 200, 500, 1024, 2048, 4096, 8192, 16384, 32768, 65536, 1 << 20 }.First(m => m >= 1 << 20 || m * 1048576 >= history.Select(x => x.Memory).DefaultIfEmpty().Max()) * 1048576;
        CpuChart.Show([.. history.Select(m => (m.At, m.Cpu))], from, to, cpuMax, $"{cpuMax:0}%", UsedRow.Percent);
        MemoryChart.Show([.. history.Select(m => (m.At, (double)m.Memory))], from, to, memoryMax, memoryMax >= 1 << 30 ? $"{memoryMax / (1 << 30):0} GB" : $"{memoryMax / (1 << 20):0} MB", v => Row.Format((long)v));
        AutomationProperties.SetName(CpuChart, $"Processor use over time for {u.Name}: {UsedCpu.Text}");
        AutomationProperties.SetName(MemoryChart, $"Memory use over time for {u.Name}: {UsedMemory.Text}");
    }

    private string Note(Used u)
    {
        if (u.Key == "self") return "This tool counts itself too. Close it and it stops completely.";
        if (u.IsWindows) return "Windows and its built-in services. Leave these alone.";
        if (u.App is null) return "The scan couldn't match this to an app in the list. Many of these are drivers or helpers, so look it up before you decide anything.";
        var starts = u.App.StartsWithWindows.Count > 0;
        if (u.App.Verdict == Verdict.LeaveAlone) return u.App.Why;
        if (!u.EverHadWindow && starts) return "Starts with Windows, and has stayed in the background the whole time you've been watching.";
        if (!u.EverHadWindow) return "Has stayed in the background the whole time you've been watching.";
        return starts ? "Starts with Windows. You've had it open while watching." : "You've had it open while watching.";
    }

    private void OnStartOver(object sender, RoutedEventArgs e) { _watcher?.StartOver(); _ticks = 0; }

    private static string Length(double s) => s < 60 ? $"{s:0} seconds" : s < 3600 ? Count((int)(s / 60), "minute") : $"{Count((int)(s / 3600), "hour")} {Count((int)(s % 3600 / 60), "minute")}";
}
