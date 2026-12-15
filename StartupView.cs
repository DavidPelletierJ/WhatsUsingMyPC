using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace BloatwareScan;

public sealed class StartRow(StartupItem item, StartupChange? change, bool twice)
{
    public StartupItem Item => item;
    public StartupChange? Change => change;
    public string Name => twice ? $"{item.Label} ({item.ListedAs})" : item.Label;
    public string Maker => item.Maker.Length > 0 ? item.Maker : "Maker not stated";
    public string State => (item.On ? "On" : "Off") + (change is not null ? ", changed here" : "");
    public bool StateOrder => item.On;
    public string Who => item.Everyone ? "Everyone" : "Just you";
    public string Spoken => $"{Name}, {State}, opens for {Who.ToLower()}";
}

// The Startup tab. Every change needs a click and then a second yes, and every change can be undone.
public partial class MainWindow
{
    private ICollectionView? _startView;

    private void FillStartup(string? message = null)
    {
        if (_scan is null) return;
        var picked = (StartList.SelectedItem as StartRow)?.Item.Id;
        var changes = StartupApps.Load();
        var items = StartupApps.Read(_scan.Apps);
        var rows = items.Select(i => new StartRow(i, changes?.FirstOrDefault(c => c.Id == i.Id), items.Count(o => o.Label == i.Label) > 1)).ToList();
        var sort = _startView?.SortDescriptions.ToList() ?? [];
        _startView = CollectionViewSource.GetDefaultView(rows);
        foreach (var s in sort) _startView.SortDescriptions.Add(s);
        _startView.Filter = o => Find.Text.Trim() is var q && (q.Length == 0 || ((StartRow)o).Name.Contains(q, StringComparison.OrdinalIgnoreCase) || ((StartRow)o).Maker.Contains(q, StringComparison.OrdinalIgnoreCase));
        StartList.ItemsSource = _startView;
        var on = rows.Count(r => r.Item.On);
        TStart.Content = $"Startup ({on})";
        StartIntro.Text = message ?? StartupApps.WhyNoChanges() ?? (changes is null ? "The saved settings used for undo can't be read, so nothing can be changed here."
            : $"{Count(on, "app")} {(on == 1 ? "opens" : "open")} when you sign in. Turning one off only stops that. The app stays installed and still works when you open it. Background services and scheduled tasks aren't listed here.");
        var undo = rows.Count(r => r.Change is not null);
        UndoAll.Content = $"Undo all ({undo})";
        UndoAll.Visibility = undo > 0 ? Visibility.Visible : Visibility.Collapsed;
        StartList.SelectedItem = rows.FirstOrDefault(r => r.Item.Id == picked);
        RefreshStartup();
        if (StartList.SelectedItem is not null) StartList.ScrollIntoView(StartList.SelectedItem);
    }

    private void RefreshStartup()
    {
        if (_startView is null) return;
        _startView.Refresh();
        StartEmpty.Visibility = _startView.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        if (StartList.SelectedItem is null && !_startView.IsEmpty) StartList.SelectedIndex = 0;
        if (_startView.IsEmpty) { StartDetails.Children.Clear(); StartSwitch.Visibility = StartUndo.Visibility = Visibility.Collapsed; }
    }

    private void OnPickStart(object sender, SelectionChangedEventArgs e)
    {
        if (StartList.SelectedItem is not StartRow r) return;
        var i = r.Item;
        StartDetails.Children.Clear();
        Text(r.Name, 20, null, true, 0, StartDetails);
        Text(i.On ? "Opens when you sign in" : "Turned off", 14, Res(i.On ? "Ink" : "Soft"), false, 6, StartDetails);
        if (i.Locked is not null) Fact("Why there's no switch here", i.Locked, StartDetails);
        if (i.App is { } a && _now?.Apps.FirstOrDefault(u => u.App == a) is { Programs: > 0 } used) Fact("Memory it's using now", Row.Format(used.Memory), StartDetails);
        if (i.App?.LastOpened is { } d) Fact("Last opened", $"{Row.Ago(d)}, on {d:MMMM d, yyyy}", StartDetails);
        if (r.Change is { } c) Fact("Changed here", $"{Row.Ago(c.When)} at {c.When:h:mm tt}. It was {(c.WasOn ? "on" : "off")} before.", StartDetails);
        Fact("What it opens", i.Opens, StartDetails);
        Fact("Listed in Windows as", i.ListedAs, StartDetails);
        StartSwitch.Content = i.Locked is not null ? "Open Windows Startup page" : i.On ? "Turn off" : "Turn on";
        StartSwitch.IsEnabled = i.Locked is not null || StartupApps.WhyNoChanges() is null;
        StartSwitch.Visibility = Visibility.Visible;
        StartUndo.Visibility = r.Change is not null ? Visibility.Visible : Visibility.Collapsed;
        StartUndo.IsEnabled = StartupApps.WhyNoChanges() is null;
    }

    private void OnSwitch(object sender, RoutedEventArgs e)
    {
        if (StartList.SelectedItem is not StartRow r || _scan is null) return;
        if (r.Item.Locked is not null) { LargeFiles.OpenSettings("startupapps"); return; }
        var on = !r.Item.On;
        var text = on
            ? $"{r.Name} will open by itself each time you sign in. You can undo this here."
            : $"{r.Name} won't open by itself the next time you sign in. It stays installed, and it isn't closed now.\n\nAnything it does in the background, such as syncing, backups or messages, will wait until you open it. You can undo this here, even after a restart.";
        if (!AskWindow.Ask(this, $"Turn {(on ? "on" : "off")} {r.Name} at sign-in?", text, [], on ? "Turn on" : "Turn off")) return;
        var problem = StartupApps.Switch(r.Item, on, _scan.Apps);
        AfterStartup(problem is null ? $"{r.Name} is now {(on ? "on" : "off")}. It takes effect the next time you sign in." : $"{r.Name} wasn't changed. {problem}");
    }

    private void OnUndoStart(object sender, RoutedEventArgs e)
    {
        if (StartList.SelectedItem is StartRow { Change: not null } r) UndoThese([r]);
    }

    private void OnUndoAll(object sender, RoutedEventArgs e) =>
        UndoThese(_startView?.SourceCollection.Cast<StartRow>().Where(r => r.Change is not null).ToList() ?? []);

    private void UndoThese(List<StartRow> rows)
    {
        if (rows.Count == 0 || _scan is null) return;
        // Something else, such as Task Manager or the app itself, has changed it since.
        var moved = rows.Count(r => r.Item.On != r.Change!.NowOn);
        var warning = moved == 0 ? null : $"{(rows.Count == 1 ? "This was" : moved == 1 ? "One of these was" : $"{moved} of these were")} changed again outside this app, so the setting you have now may be one you chose.";
        if (!AskWindow.Ask(this, rows.Count == 1 ? $"Undo the change to {rows[0].Name}?" : $"Undo {rows.Count} changes?", "This puts back the setting from before you first changed it here.",
            [.. rows.Select(r => (r.Name, $"{(r.Item.On ? "On" : "Off")} now, back to {(r.Change!.WasOn ? "on" : "off")}"))], rows.Count == 1 ? "Undo" : "Undo all", warning)) return;
        var problems = rows.Select(r => (r.Name, Why: StartupApps.Undo(r.Item, _scan.Apps))).Where(p => p.Why is not null).ToList();
        var done = rows.Count - problems.Count;
        AfterStartup((done > 0 ? $"{(rows.Count == 1 ? rows[0].Name + " is" : Count(done, "setting") + (done == 1 ? " is" : " are"))} back to how {(done == 1 ? "it was" : "they were")}. " : "") + (problems.Count > 0 ? $"{problems[0].Name} wasn't changed. {problems[0].Why}" : ""));
    }

    private void AfterStartup(string message)
    {
        // Keep the other tabs in step.
        foreach (var group in StartupApps.Read(_scan!.Apps).Where(i => i.App is not null).GroupBy(i => (i.App, How: i.Id.StartsWith("store|") ? "App startup setting" : "Opens when you sign in")))
        {
            group.Key.App!.StartsWithWindows.RemoveAll(s => s == group.Key.How);
            group.Key.App.StartupTurnedOff.RemoveAll(s => s == group.Key.How);
            foreach (var on in group.Select(i => i.On).Distinct()) (on ? group.Key.App.StartsWithWindows : group.Key.App.StartupTurnedOff).Add(group.Key.How);
        }
        _view?.Refresh();
        FillStartup(message);
        ShowSince();
    }
}
