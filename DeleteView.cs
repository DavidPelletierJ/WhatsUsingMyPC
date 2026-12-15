using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace BloatwareScan;

public sealed class BinRow(BinItem item) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    private bool _ticked;
    public BinItem Item => item;
    public bool Ticked { get => _ticked; set { _ticked = value; PropertyChanged?.Invoke(this, new(nameof(Ticked))); } }
    public string Name => Path.GetFileName(item.From.TrimEnd('\\'));
    public string Where => Path.GetDirectoryName(item.From) ?? "";
    public long SizeBytes => item.Bytes;
    public string Size => Row.Format(item.Bytes);
    public DateTime DeletedOrder => item.Deleted;
    public string Deleted => Row.Ago(item.Deleted);
    public string Spoken => $"{Name}, {Size}, deleted {Deleted}, from {Where}";
}

// Moving things to the Recycle Bin, and the Recycle Bin tab. Nothing here happens without a tick or click and then a second yes.
public partial class MainWindow
{
    private List<BigItem> _extras = [];
    private ICollectionView? _binView;
    private bool _busy;

    // ---- The button in the Large files tab ----

    private void ShowDelete(BigItem item)
    {
        Remove.Visibility = Visibility.Collapsed;
        if (item.Path == SystemSpace.RecycleBin || _scan is null) return;
        if (item.Action.Length == 0 && Deleter.WhyNot(item.Path, _scan.Apps) is { } why) { Fact("Can't be deleted here", why, FileDetails); return; }
        if (item.Action == "uninstall") { if (AppFor(item) is { } app) SetUninstall(Remove, app); return; }
        Remove.Content = item.Action switch { "storage" => "Open Windows Storage page", _ => "Move to Recycle Bin" };
        Remove.IsEnabled = !_busy;
        Remove.Visibility = Visibility.Visible;
    }

    private async void OnRemove(object sender, RoutedEventArgs e)
    {
        if (FileList.SelectedItem is not FileRow { Item: var item } || _scan is null || _busy) return;
        switch (item.Action)
        {
            case "uninstall": if (AppFor(item) is { } app) AskUninstall(app); return;
            case "storage":
                if (AskWindow.Ask(this, $"Open Storage settings for {item.Title}?", "Windows has to remove this itself. Choose what to clear on the page that opens, and leave anything you're unsure about.", [(item.Title, Row.Format(item.Bytes))], "Open Windows Storage page", WindowsWarning))
                    LargeFiles.OpenSettings("storagesense");
                return;
            case "extras": await RemoveExtras(item); return;
        }

        Busy(true);
        FilesIntro.Text = "Checking exactly what's there now.";
        var now = await Task.Run(() => Deleter.WhyNot(item.Path, _scan.Apps) is null ? Deleter.Look(item.Path) : null);
        var problem = now is null ? Deleter.WhyNot(item.Path, _scan.Apps) ?? "It changed while being checked. Try again." : Deleter.WhyNotBin(item.Path, now.Bytes);
        if (problem is null)
        {
            var text = $"You can put it back from the Recycle Bin tab. You'll only get the {Row.Format(now!.Bytes)} back after you delete it from there.\n\nIt's in {Path.GetDirectoryName(item.Path)}"
                + (item.IsFolder ? $" and has {Count((int)Math.Min(now.Files, int.MaxValue), "file")} inside. The newest change was {Row.Ago(now.Changed).ToLower()}." : $". It was last changed {Row.Ago(now.Changed).ToLower()}.")
                + (now.SomeUnreadable ? " Some of what's inside couldn't be read, so it may be bigger than shown." : "");
            var warning = Deleter.InOneDrive(item.Path) ? "This is in OneDrive, so it will also disappear from your other devices." : null;
            if (!AskWindow.Ask(this, "Move this to the Recycle Bin?", text, [(Path.GetFileName(item.Path), Row.Format(now.Bytes))], "Move to Recycle Bin", warning)) { Busy(false); FillFiles(); return; }
            problem = await Deleter.Recycle(item.Path, _scan.Apps);
        }
        Busy(false);
        if (problem is null && _files is not null)
        {
            bool Gone(BigItem f) => f.Path.Equals(item.Path, StringComparison.OrdinalIgnoreCase) || f.Path.StartsWith(item.Path + @"\", StringComparison.OrdinalIgnoreCase);
            _files = _files with
            {
                // A file moved out of a listed folder makes that folder smaller.
                Folders = [.. _files.Folders.Where(f => !Gone(f)).Select(f => item.Path.StartsWith(f.Path + @"\", StringComparison.OrdinalIgnoreCase) ? f with { Bytes = Math.Max(0, f.Bytes - now!.Bytes) } : f).OrderByDescending(f => f.Bytes)],
                Files = [.. _files.Files.Where(f => !Gone(f))],
                FilesOverLimit = _files.FilesOverLimit - _files.Files.Count(Gone)
            };
        }
        AfterChange();
        FilesIntro.Text = problem is null ? $"{Path.GetFileName(item.Path)} is in the Recycle Bin. To undo it, open the Recycle Bin tab, tick it and choose Put back." : $"Nothing was deleted. {problem}";
    }

    private const string WindowsWarning = "These belong to Windows. They're on a short list of things it can do without, but you're the one deciding. If you're not sure, choose Cancel.";

    private async Task RemoveExtras(BigItem item)
    {
        Busy(true);
        FilesIntro.Text = "Checking exactly what's there now.";
        var items = await Task.Run(() => Extras.Targets(item.Title));
        var total = items.Sum(i => i.Bytes);
        (int Moved, int Left, long Bytes, string? Problem) result = (0, 0, 0, items.Count == 0 ? "There's nothing old enough left to move." : null);
        if (items.Count > 0)
        {
            if (!AskWindow.Ask(this, $"Move {item.Title.ToLower()} to the Recycle Bin?", $"{item.Advice} Anything in use is skipped. You can put them back from the Recycle Bin tab.",
                [.. items.OrderByDescending(i => i.Bytes).Select(i => (Path.GetFileName(i.Path), Row.Format(i.Bytes)))], $"Move {Count(items.Count, "item")}, {Row.Format(total)}", WindowsWarning)) { Busy(false); FillFiles(); return; }
            result = await Extras.Recycle(item.Title, [.. items.Select(i => i.Path)]);
        }
        _extras = await Task.Run(() => Extras.Find(_scan!.Apps, default));
        Busy(false);
        AfterChange();
        FilesIntro.Text = result.Problem is { } p ? $"Nothing was deleted. {p}" : $"Moved {Count(result.Moved, "item")}, {Row.Format(result.Bytes)}, to the Recycle Bin." + (result.Left > 0 ? $" {Count(result.Left, "item")} stayed because Windows or a program is using them." : "");
    }

    private void Busy(bool on)
    {
        _busy = on;
        Again.IsEnabled = !on;
        Remove.IsEnabled = Uninstall.IsEnabled = !on;
        BinPage.IsEnabled = !on;
        Cursor = on ? System.Windows.Input.Cursors.Wait : null;
    }

    private void AfterChange()
    {
        if (_system is not null)
        {
            var bin = SystemSpace.BinSize(null) ?? (Bytes: 0, Items: 0);
            _system = _system with { RecycleBytes = bin.Bytes, RecycleItems = bin.Items };
        }
        if (_scan is not null) ShowOverview(_scan);
        FillFiles();
        FillBin();
    }

    // ---- The Recycle Bin tab ----

    private void FillBin()
    {
        var rows = Bin.Read().Select(i => new BinRow(i)).ToList();
        foreach (var r in rows) r.PropertyChanged += (_, _) => CountTicks();
        _binView = CollectionViewSource.GetDefaultView(rows);
        _binView.Filter = o => Find.Text.Trim() is var q && (q.Length == 0 || ((BinRow)o).Item.From.Contains(q, StringComparison.OrdinalIgnoreCase));
        BinList.ItemsSource = _binView;
        TBin.Content = $"Recycle Bin ({rows.Count})";
        BinIntro.Text = rows.Count == 0 ? "Your Recycle Bin is empty." : $"{Count(rows.Count, "item")} using {Row.Format(rows.Sum(r => r.SizeBytes))}. Tick what you want, then put it back or delete it for good. Nothing is ticked for you.";
        RefreshBin();
    }

    private void RefreshBin()
    {
        if (_binView is null) return;
        _binView.Refresh();
        // A tick you can't see is easy to forget, so searching clears the ticks on anything it hides.
        var shown = _binView.Cast<BinRow>().ToHashSet();
        foreach (var r in _binView.SourceCollection.Cast<BinRow>().Where(r => r.Ticked && !shown.Contains(r))) r.Ticked = false;
        BinEmpty.Visibility = shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        CountTicks();
    }

    private List<BinRow> Ticked() => _binView?.SourceCollection.Cast<BinRow>().Where(r => r.Ticked).ToList() ?? [];

    private void CountTicks()
    {
        var ticked = Ticked();
        var shown = _binView?.Cast<BinRow>().Count() ?? 0;
        BinCount.Text = ticked.Count == 0 ? "Nothing ticked" : $"{Count(ticked.Count, "item")} ticked, {Row.Format(ticked.Sum(r => r.SizeBytes))}";
        BinBack.IsEnabled = BinGone.IsEnabled = ticked.Count > 0;
        BinAll.IsChecked = ticked.Count == 0 ? false : ticked.Count == shown ? true : null;
        BinAll.IsEnabled = shown > 0;
    }

    private void OnTickAll(object sender, RoutedEventArgs e)
    {
        var on = Ticked().Count < (_binView?.Cast<BinRow>().Count() ?? 0);
        foreach (var r in _binView?.Cast<BinRow>().ToList() ?? []) r.Ticked = on;
        CountTicks();
    }

    private async void OnPutBack(object sender, RoutedEventArgs e) => await Finish(Ticked(), false);

    private async void OnDeleteForGood(object sender, RoutedEventArgs e)
    {
        var ticked = Ticked();
        if (ticked.Count == 0 || _busy) return;
        if (AskWindow.Ask(this, $"Delete {Count(ticked.Count, "item")} for good?", "Check the list one last time.", [.. ticked.Select(r => (r.Name, r.Size))], $"Delete for good, {Row.Format(ticked.Sum(r => r.SizeBytes))}",
            "This can't be undone. These won't be in the Recycle Bin anymore, and this app can't bring them back.", "I've checked the list and I don't need these"))
            await Finish(ticked, true);
    }

    private async Task Finish(List<BinRow> rows, bool forGood)
    {
        if (rows.Count == 0 || _busy) return;
        Busy(true);
        BinIntro.Text = forGood ? "Deleting." : "Putting things back.";
        var items = rows.Select(r => r.Item).ToList();
        var problems = await (forGood ? Bin.DeleteForGood(items) : Bin.PutBack(items));
        if (forGood) await Task.Run(() => Before.Deleted(items.Except(problems.Select(p => p.Item))));
        Busy(false);
        AfterChange();
        ShowSince();
        var done = items.Count - problems.Count;
        BinIntro.Text = (done == 0 ? "" : forGood ? $"Deleted {Count(done, "item")} for good. " : $"Put back {Count(done, "item")}. Scan again to see {(done == 1 ? "it" : "them")} in the other tabs. ")
            + (problems.Count == 0 ? "" : $"{Count(problems.Count, "item")} couldn't be {(forGood ? "deleted" : "put back")}. {Path.GetFileName(problems[0].Item.From)}: {problems[0].Why}");
    }
}
