using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace BloatwareScan;

public sealed class Row(AppEntry app)
{
    private static readonly Brush Amber = new SolidColorBrush(Color.FromRgb(0xF5, 0xB9, 0x5A));
    private static readonly Brush Ink = new SolidColorBrush(Color.FromRgb(0xF0, 0xF2, 0xF5));
    private static readonly Brush Soft = new SolidColorBrush(Color.FromRgb(0xA3, 0xAD, 0xBA));

    public AppEntry App => app;
    public string Name => app.Name;
    public string Publisher => app.Publisher;
    public long SizeBytes => app.SizeBytes;
    public string Size => app.SizeKind == SizeKind.Unknown ? "Unknown" : Format(app.SizeBytes) + (app.SizeKind == SizeKind.AtLeast ? " or more" : "");
    public string Starts => app.StartsWithWindows.Count > 0 ? "Yes" : app.StartupTurnedOff.Count > 0 ? "Turned off" : "None found";
    public string Opened => app.LastOpened is { } d ? Ago(d) : "No record";
    public DateTime OpenedOrder => app.LastOpened ?? DateTime.MaxValue; // Oldest first, with "No record" at the end.
    public string VerdictText => app.Verdict switch { Verdict.Likely => "Likely bloatware", Verdict.LeaveAlone => "Leave alone", _ => "Your call" };
    public Brush VerdictBrush => app.Verdict switch { Verdict.Likely => Amber, Verdict.LeaveAlone => Soft, _ => Ink };
    public string Spoken => $"{Name}, storage {Size}, last opened: {Opened}, starts with Windows: {Starts}";

    public static string Format(long b) => b >= 1L << 40 ? $"{b / (double)(1L << 40):0.0} TB" : b >= 1L << 30 ? $"{b / (double)(1L << 30):0.0} GB" : b >= 1L << 20 ? $"{b / (double)(1L << 20):0} MB" : b > 0 ? "Under 1 MB" : "0 MB";

    public static string Ago(DateTime d)
    {
        var days = (DateTime.Today - d.Date).Days;
        return days <= 0 ? "Today" : days == 1 ? "Yesterday" : days < 60 ? $"{days} days ago" : days < 730 ? $"{(int)(days / 30.44)} months ago" : $"{days / 365} years ago";
    }
}

public sealed class FileRow(BigItem item)
{
    public BigItem Item => item;
    public string Name => item.Title.Length > 0 ? item.Title : System.IO.Path.GetFileName(item.Path);
    public string Where => item.Path == SystemSpace.RecycleBin ? "All drives" : item.Title.Length > 0 ? item.Path : System.IO.Path.GetDirectoryName(item.Path) ?? "";
    public long SizeBytes => item.Bytes;
    public string Size => Row.Format(item.Bytes);
    public string Kind => item.Kind;
    public DateTime ChangedOrder => item.Changed;
    public string Changed => item.Changed == default ? "" : Row.Ago(item.Changed);
    public string Spoken => $"{Name}, {Kind}, {Size}, last changed {Changed}";
}

public partial class MainWindow : Window
{
    private readonly string? _onlyIn;
    private FilesResult? _files;
    private SystemResult? _system;
    private bool _closed;
    private string _storageHead = "", _storageSub = "";
    private ICollectionView? _fileView;
    private CancellationTokenSource _stop = new();
    private ICollectionView? _view;
    private ScanResult? _scan;
    private Brush Res(string name) => (Brush)FindResource(name);

    public MainWindow(string? onlyIn = null)
    {
        _onlyIn = onlyIn;
        InitializeComponent();
        Loaded += (_, _) => Scan();
        Closed += (_, _) => { _closed = true; _stop.Cancel(); };
    }

    private void OnScan(object sender, RoutedEventArgs e) { Notice.Visibility = Visibility.Collapsed; Scan(); }

    private async void Scan()
    {
        Again.IsEnabled = false;
        Headline.Text = "Looking at this PC";
        _stop.Cancel();
        _stop = new();
        _files = null;
        _system = null;
        try
        {
            var progress = new Progress<string>(t => { if (!Again.IsEnabled) Sub.Text = t; });
            _scan = await Task.Run(() => Scanner.Run(progress));
            Again.IsEnabled = true;
            _view = CollectionViewSource.GetDefaultView(_scan.Apps.Select(a => new Row(a)).ToList());
            _view.Filter = Show;
            _view.SortDescriptions.Add(new("SizeBytes", ListSortDirection.Descending));
            List.ItemsSource = _view;
            ShowOverview(_scan);
            FillStartup();
            ShowSince();
            Switch();
            Watch(_scan.Apps);
            FindFiles(_scan, _stop.Token);
        }
        catch (Exception x)
        {
            Again.IsEnabled = true;
            Headline.Text = "The scan stopped early";
            Sub.Text = $"Nothing on this PC was changed. What went wrong: {x.Message}";
        }
    }

    // ---- Large files and folders ----

    // Takes longer than the app scan, so it carries on while the rest of the window is ready to use.
    private async void FindFiles(ScanResult scan, CancellationToken stop)
    {
        FillFiles();
        try
        {
            var result = await Task.Run(() => (LargeFiles.Run(scan.Apps, _onlyIn, null, stop), SystemSpace.Run(scan.Apps, stop), Extras.Find(scan.Apps, stop)), stop);
            if (stop.IsCancellationRequested) return;
            (_files, _system, _extras) = result;
            FillBin();
            ShowOverview(scan);
            FillFiles();
        }
        catch (OperationCanceledException) { }
        catch (Exception x) { if (!stop.IsCancellationRequested) FilesIntro.Text = $"The search for large files stopped early. Nothing was changed. What went wrong: {x.Message}"; }
    }

    private void OnKind(object sender, RoutedEventArgs e) => FillFiles();

    private void FillFiles()
    {
        if (_scan is null) return;
        FileDetails.Children.Clear();
        OpenPlace.Visibility = Remove.Visibility = Visibility.Collapsed;
        if (_files is null || _system is null)
        {
            FilesIntro.Text = "Still looking through your files. You can use the other tabs while it finishes.";
            FileList.ItemsSource = null;
            FilesEmpty.Visibility = Visibility.Collapsed;
            return;
        }
        var folders = ShowFolders.IsChecked == true;
        var system = ShowSystem.IsChecked == true;
        ChangedHead.Content = ShowExtras.IsChecked == true ? "Last used" : "Last changed";
        FilesIntro.Text = system
            ? "Windows, and program folders that aren't counted under an app. Most of this is needed, so it's here to explain where your space goes."
            : ShowExtras.IsChecked == true
            ? "Windows files and apps that Windows can do without. Files and apps it needs are left out, and you'll get a warning before anything is removed."
            : folders
            ? "Folders over 1 GB that aren't part of Windows or an app in the other tabs. Size alone doesn't make something unneeded, so look inside before you delete it."
            : $"{(_files.FilesOverLimit > _files.Files.Count ? $"The {_files.Files.Count} largest of {_files.FilesOverLimit:N0} single files" : "Single files")} over 100 MB. Many of these are inside the folders in the other list, so don't add the two together.";
        var view = CollectionViewSource.GetDefaultView((system ? _system.Parts.Where(p => p.Path != SystemSpace.RecycleBin) : ShowExtras.IsChecked == true ? _extras : folders ? _files.Folders : _files.Files).Select(f => new FileRow(f)).ToList());
        view.Filter = o => Find.Text.Trim() is var q && (q.Length == 0 || ((FileRow)o).Item.Path.Contains(q, StringComparison.OrdinalIgnoreCase));
        FileList.ItemsSource = _fileView = view;
        RefreshFiles();
    }

    private void RefreshFiles()
    {
        if (_fileView is null || _files is null) return;
        _fileView.Refresh();
        FilesEmpty.Text = Find.Text.Trim().Length > 0 ? "Nothing matches your search." : "Nothing this large was found.";
        FilesEmpty.Visibility = _fileView.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        if (FileList.SelectedItem is null && !_fileView.IsEmpty) FileList.SelectedIndex = 0;
        if (_fileView.IsEmpty) { FileDetails.Children.Clear(); OpenPlace.Visibility = Remove.Visibility = Visibility.Collapsed; }
    }

    private void OnPickFile(object sender, SelectionChangedEventArgs e)
    {
        if (FileList.SelectedItem is not FileRow r) return;
        FileDetails.Children.Clear();
        Text(r.Name, 20, null, true, 0, FileDetails);
        Text(r.Kind, 14, Res("Soft"), false, 6, FileDetails);
        Text(r.Item.Advice, 14, null, false, 14, FileDetails);
        Fact("Storage", r.Size, FileDetails);
        var app = r.Item.Action == "uninstall";
        if (r.Item.Changed != default) Fact(app ? "Last opened" : r.Item.IsFolder ? "Newest change inside" : "Last changed", $"{r.Changed}, on {r.Item.Changed:MMMM d, yyyy}", FileDetails);
        if (!app) Fact("Where it is", r.Item.Path, FileDetails);
        OpenPlace.Visibility = app ? Visibility.Collapsed : Visibility.Visible;
        ShowDelete(r.Item);
    }

    private void OnOpenPlace(object sender, RoutedEventArgs e)
    {
        if (FileList.SelectedItem is not FileRow r) return;
        if (Directory.Exists(r.Item.Path) || File.Exists(r.Item.Path)) LargeFiles.ShowInExplorer(r.Item.Path);
        else Text("This isn't there anymore. Scan again to update the list.", 14, Res("Hot"), false, 16, FileDetails);
    }

    // ---- Overview ----

    private void ShowOverview(ScanResult r)
    {
        List<AppEntry> In(Category c) => r.Apps.Where(a => a.Category == c).ToList();
        var (games, unused, bloat, other) = (In(Category.Games), In(Category.Unused), In(Category.Bloatware), In(Category.Other));
        var groups = new[]
        {
            (Tab: TUnused, Name: "Unused apps", Text: $"{Count(unused.Count, "app")} not opened in {r.UnusedAfterDays} days", Bytes: Scanner.Total(unused)),
            (Tab: TGames, Name: "Games", Text: Count(games.Count, "game"), Bytes: Scanner.Total(games)),
            (Tab: TFiles, Name: "Large files and folders", Text: _files is null ? "Still looking" : $"{Count(_files.Folders.Count, "folder")} over 1 GB, outside your apps", Bytes: _files?.Folders.Sum(f => f.Bytes) ?? 0),
            (Tab: TBin, Name: "Recycle Bin", Text: _system is null ? "Still looking" : Count((int)_system.RecycleItems, "deleted item"), Bytes: _system?.RecycleBytes ?? 0),
            (Tab: ShowSystem, Name: "Windows and shared", Text: _system is null ? "Still looking" : "Windows and folders programs share", Bytes: _system?.Bytes ?? 0),
            (Tab: TBloat, Name: "Bloatware", Text: $"{Count(bloat.Count, "app")} you probably don't need", Bytes: Scanner.Total(bloat)),
            (Tab: TAll, Name: "Other apps", Text: $"{Count(other.Count, "app")} in use, needed by Windows, or with no record", Bytes: Scanner.Total(other))
        };
        TUnused.Content = $"Unused apps ({unused.Count})";
        TGames.Content = $"Games ({games.Count})";
        TGames.Visibility = games.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        TBloat.Content = $"Bloatware ({bloat.Count})";
        TAll.Content = $"All apps ({r.Apps.Count})";

        var top = groups.MaxBy(g => g.Bytes);
        _storageHead = $"{top.Name} {(top.Name is "Bloatware" or "Recycle Bin" ? "takes" : "take")} up the most space: {Row.Format(top.Bytes)}";
        _storageSub = $"{Count(r.Apps.Count, "app")} using {Row.Format(Scanner.Total(r.Apps))}. {DriveText()}";
        Heads();
        TFiles.Content = _files is null ? "Large files" : $"Large files ({_files.Folders.Count})";
        Foot.Text = "Nothing is removed or turned off unless you choose it and then confirm it. "
            + $"Not listed: {r.WindowsParts} parts of Windows, {r.HiddenEntries} components and updates that Windows also hides, and {r.Helpers} helper parts of programs already listed."
            + (r.UnmatchedStartup.Count > 0 ? $" {Count(r.UnmatchedStartup.Count, "other startup item")} couldn't be matched to an app. Hover here to see them." : "");
        Foot.ToolTip = r.UnmatchedStartup.Count > 0 ? string.Join("\n", r.UnmatchedStartup) : null;

        Bars.Children.Clear();
        foreach (var g in groups.Where(g => g.Tab != TGames || games.Count > 0))
        {
            var waiting = _files is null && (g.Tab == TFiles || g.Tab == ShowSystem || g.Tab == TBin);
            var share = top.Bytes > 0 && g.Bytes > 0 ? Math.Max(0.005, g.Bytes / (double)top.Bytes) : 0; // Always leave a sliver to see.
            var bar = new Grid { Height = 8, Margin = new Thickness(0, 10, 0, 0), Background = Res("Up") };
            bar.ColumnDefinitions.Add(new() { Width = new GridLength(share, GridUnitType.Star) });
            bar.ColumnDefinitions.Add(new() { Width = new GridLength(1 - share, GridUnitType.Star) });
            bar.Children.Add(new Border { Background = Res("Hot") });
            var box = new StackPanel();
            box.Children.Add(Pair(g.Name, waiting ? "" : Row.Format(g.Bytes), g.Text));
            box.Children.Add(bar);
            Bars.Children.Add(Line(box, $"{g.Name}, {g.Text}, {Row.Format(g.Bytes)}", () =>
            {
                if (g.Tab == TFiles) ShowFolders.IsChecked = true;
                g.Tab.IsChecked = true;
                if (g.Tab != ShowSystem) return;
                TFiles.IsChecked = true;
            }));
        }
        if (_system is not null && _onlyIn is null && _system.DriveUsed - groups.Sum(g => g.Bytes) is > 0 and var rest)
            Bars.Children.Add(new TextBlock
            {
                Text = $"The other {Row.Format(rest)} in use is smaller files, plus anything Windows keeps private, such as restore points.",
                Foreground = Res("Soft"), FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0)
            });

        var cutoff = DateTime.Now.AddDays(-r.UnusedAfterDays);
        var old = games.Concat(unused).Where(a => a.LastOpened < cutoff && !a.RunningNow).OrderByDescending(a => a.SizeBytes).ToList();
        OldTitle.Text = old.Count > 0 ? $"{Row.Format(Scanner.Total(old))} you haven't opened in {r.UnusedAfterDays} days" : $"Nothing has gone unopened for {r.UnusedAfterDays} days";
        Old.Children.Clear();
        foreach (var a in old.Take(6))
        {
            var row = new Row(a);
            var box = new StackPanel();
            box.Children.Add(Pair(a.Name, row.Size));
            box.Children.Add(new TextBlock { Text = $"Last opened {char.ToLower(row.Opened[0])}{row.Opened[1..]}", Foreground = Res("Soft"), FontSize = 13, Margin = new Thickness(0, 2, 0, 0) });
            Old.Children.Add(Line(box, row.Spoken, () =>
            {
                (a.Category == Category.Games ? TGames : TUnused).IsChecked = true;
                List.SelectedItem = List.Items.Cast<Row>().FirstOrDefault(x => x.App == a);
                List.ScrollIntoView(List.SelectedItem);
            }));
        }
    }

    // The Activity tab is about speed and the others are about storage, so the headline follows the tab.
    private void Heads()
    {
        if (!Again.IsEnabled) return;
        var speed = TActivity.IsChecked == true && _now is not null;
        Headline.Text = speed ? $"{Row.Format(_now!.MemoryUsed)} of {Row.Format(_now.MemoryTotal)} memory in use" : _storageHead;
        Sub.Text = speed ? $"Processor {UsedRow.Percent(_now!.CpuNow)} busy right now. Apps add up to less than the total, because shared memory and drivers aren't counted under any one app." : _storageSub;
    }

    private static string Count(int n, string thing) => $"{n} {thing}{(n == 1 ? "" : "s")}";

    private static string DriveText()
    {
        var d = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory)!);
        return $"Drive {d.Name[..2]} has {Row.Format(d.AvailableFreeSpace)} free of {Row.Format(d.TotalSize)}.";
    }

    private static readonly Brush Ink = new SolidColorBrush(Color.FromRgb(0xF0, 0xF2, 0xF5));

    private static Grid Pair(string left, string right, string note = "")
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new());
        g.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var l = new TextBlock { Foreground = Ink, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 16, 0) };
        l.Inlines.Add(new System.Windows.Documents.Run(left) { FontWeight = FontWeights.SemiBold });
        if (note.Length > 0) l.Inlines.Add(new System.Windows.Documents.Run("   " + note) { FontSize = 13, Foreground = new SolidColorBrush(Color.FromRgb(0xA3, 0xAD, 0xBA)) });
        g.Children.Add(l);
        var r = new TextBlock { Text = right, Foreground = Ink };
        Grid.SetColumn(r, 1);
        g.Children.Add(r);
        return g;
    }

    private Button Line(UIElement content, string spoken, Action click)
    {
        var b = new Button { Content = content, Style = (Style)FindResource("Line") };
        AutomationProperties.SetName(b, spoken);
        b.Click += (_, _) => click();
        return b;
    }

    // ---- The lists ----

    private bool Show(object o)
    {
        var r = (Row)o;
        var tab = TUnused.IsChecked == true ? r.App.Category == Category.Unused : TGames.IsChecked == true ? r.App.Category == Category.Games : TBloat.IsChecked != true || r.App.Category == Category.Bloatware;
        var q = Find.Text.Trim();
        return tab && (q.Length == 0 || r.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || r.Publisher.Contains(q, StringComparison.OrdinalIgnoreCase));
    }

    private void OnTab(object sender, RoutedEventArgs e) => Switch();
    private void OnFind(object sender, TextChangedEventArgs e) { Refresh(); RefreshFiles(); RefreshBin(); RefreshStartup(); _usedView?.Refresh(); ShowActivity(); }

    private void Switch()
    {
        if (_scan is null || _view is null) return;
        var overview = TOverview.IsChecked == true;
        Overview.Visibility = overview ? Visibility.Visible : Visibility.Collapsed;
        var files = TFiles.IsChecked == true;
        Files.Visibility = files ? Visibility.Visible : Visibility.Collapsed;
        var activity = TActivity.IsChecked == true;
        Activity.Visibility = activity ? Visibility.Visible : Visibility.Collapsed;
        var bin = TBin.IsChecked == true;
        if (bin && BinPage.Visibility != Visibility.Visible && !_busy) FillBin();
        BinPage.Visibility = bin ? Visibility.Visible : Visibility.Collapsed;
        var start = TStart.IsChecked == true;
        if (start && StartPage.Visibility != Visibility.Visible) FillStartup();
        StartPage.Visibility = start ? Visibility.Visible : Visibility.Collapsed;
        Browse.Visibility = overview || files || activity || bin || start ? Visibility.Collapsed : Visibility.Visible;
        FindBox.Visibility = overview ? Visibility.Hidden : Visibility.Visible;
        Intro.Text = TUnused.IsChecked == true ? $"Apps you haven't opened in {_scan.UnusedAfterDays} days, going by Windows' own records. If another program opens an app for you, it may be used more than this shows."
            : TGames.IsChecked == true ? "Removing a game frees up storage, but it rarely makes a PC faster. Check that your saves are backed up before you remove one."
            : TBloat.IsChecked == true ? "Apps that came with your PC or were promoted to you, that nothing else needs, and that are mainly an ad, a duplicate or retired."
            : $"Everything the scan found. Windows has no record of when {_scan.Apps.Count(a => a.LastOpened is null)} of these were last opened, so that doesn't mean they're unused.";
        if (Find.Text.Length > 0) Find.Clear();
        List.SelectedItem = null;
        Refresh();
        Heads();
        ShowActivity();
    }

    private void Refresh()
    {
        if (_view is null) return;
        _view.Refresh();
        Empty.Text = Find.Text.Trim().Length > 0 ? "No apps match your search." : "Nothing here. That's a good thing.";
        Empty.Visibility = _view.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        if (List.SelectedItem is null && !_view.IsEmpty) List.SelectedIndex = 0;
        if (_view.IsEmpty) { Details.Children.Clear(); Uninstall.Visibility = Visibility.Collapsed; }
    }

    private void OnSort(object sender, RoutedEventArgs e)
    {
        if ((TFiles.IsChecked == true ? _fileView : TActivity.IsChecked == true ? _usedView : TBin.IsChecked == true ? _binView : TStart.IsChecked == true ? _startView : _view) is not { } view) return;
        var by = (string)((Button)sender).Tag;
        var first = by is "SizeBytes" or "Starts" or "Memory" or "CpuAverage" or "DeletedOrder" or "StateOrder" ? ListSortDirection.Descending : ListSortDirection.Ascending;
        var flip = view.SortDescriptions.Count > 0 && view.SortDescriptions[0] is var s && s.PropertyName == by && s.Direction == first;
        using (view.DeferRefresh())
        {
            view.SortDescriptions.Clear();
            view.SortDescriptions.Add(new(by, flip ? (first == ListSortDirection.Ascending ? ListSortDirection.Descending : ListSortDirection.Ascending) : first));
            if (by != "Name") view.SortDescriptions.Add(new("Name", ListSortDirection.Ascending));
        }
    }

    private void OnPick(object sender, SelectionChangedEventArgs e)
    {
        if (List.SelectedItem is not Row r) return;
        var a = r.App;
        Details.Children.Clear();
        Text(r.Name, 20, null, true);
        if (a.Category == Category.Games) Text("Game", 14, Res("Soft"), false, 6);
        else
        {
            Text(r.VerdictText, 14, r.VerdictBrush, false, 6);
            Text(a.Why, 14, null, false, 14);
        }
        SetUninstall(Uninstall, a);
        if (a.IsEpic) Fact("Removing it", "Uninstall this from your library in the Epic Games Launcher.");
        Fact("Last opened", a.LastOpened is { } d ? $"{r.Opened}, on {d:MMMM d, yyyy}. From {(a.LastOpenedSource == "Steam" ? "Steam's" : "Windows'")} records.{(a.LastOpenedSource == "Windows" && a.Category == Category.Games ? " If you start it from a game launcher, you may have played more recently." : "")}" : "No record. That doesn't mean it's unused.");
        Fact("Running now", a.RunningNow ? "Yes" : "Not that the scan can see");
        Fact("Storage", a.SizeKind switch { SizeKind.Measured => $"{r.Size}, measured on this PC", SizeKind.Reported => $"{r.Size}, as reported by its installer", SizeKind.AtLeast => $"{r.Size}. The app doesn't say where all its files are.", _ => "Unknown. The app doesn't say where it's installed." });
        Fact("Starts with Windows", a.StartsWithWindows.Count > 0 ? string.Join(". ", a.StartsWithWindows.Distinct()) : a.StartupTurnedOff.Count > 0 ? "It can, but that's turned off" : "Nothing found");
        Fact("Made by", a.Publisher.Length > 0 ? a.Publisher : "Not stated");
        if (a.IsStore) Fact("Came with Windows", a.CameWithWindows ? "Yes" : "Not on Windows' list");
        if (a.Version.Length > 0) Fact("Version", a.Version);
    }

    private void Fact(string label, string value, Panel? to = null)
    {
        Text(label, 13, Res("Soft"), false, 16, to);
        Text(value, 14, null, false, 2, to);
    }

    private void Text(string text, double size, Brush? brush, bool bold, double top = 0, Panel? to = null) => (to ?? Details).Children.Add(new TextBlock
    {
        Text = text, FontSize = size, Foreground = brush ?? Res("Ink"), TextWrapping = TextWrapping.Wrap,
        FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, Margin = new Thickness(0, top, 0, 0)
    });
}
