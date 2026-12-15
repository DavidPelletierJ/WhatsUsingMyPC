using System.IO;
using System.Windows;

namespace BloatwareScan;

// "Since you started" on the Overview tab.
public partial class MainWindow
{
    private StartingPoint? _start;
    private List<Gone> _gone = [];
    private int _sinceRun;

    private async void ShowSince()
    {
        if (_scan is not { } scan) return;
        var run = ++_sinceRun;
        string? problem = null;
        try
        {
            (_start, _gone, problem) = await Task.Run(() =>
            {
                if (StartupApps.WhyNoChanges() is { } no) return (null, [], no);
                if (!Before.Exists && Before.Save(Before.Take(scan.Apps, true)) is { } failed) return (null, [], failed);
                return Before.Load() is { } s ? (s, Before.AppsGone(s, scan.Apps), (string?)null) : ((StartingPoint?)null, new List<Gone>(), "The saved starting point can't be read. You can start a new comparison.");
            });
        }
        catch (Exception x) { problem = $"The comparison stopped early. What went wrong: {x.Message}"; _start = null; }
        if (run != _sinceRun || _closed) return; // A newer one is on its way.

        Since.Visibility = Visibility.Visible;
        SinceMore.Visibility = StartupApps.WhyNoChanges() is null ? Visibility.Visible : Visibility.Collapsed;
        if (_start is not { } start)
        {
            (SinceTitle.Text, SinceHead.Text, SinceDrive.Text) = ("Since you started", "Can't compare right now", problem ?? "");
            SinceMore.Content = "Start a new comparison";
            return;
        }
        SinceMore.Content = "See the details";
        SinceTitle.Text = $"Since you started, {start.When:MMMM d} at {start.When:h:mm tt}";
        var parts = new List<string>();
        if (start.FileBytes + _gone.Sum(g => g.Bytes) is > 0 and var freed) parts.Add($"{Row.Format(freed)} freed");
        if (_gone.Count > 0) parts.Add($"{Count(_gone.Count, "app")} removed");
        var fewer = start.OpensAtSignIn.Count - StartupApps.Read(scan.Apps).Count(i => i.On);
        if (fewer != 0) parts.Add($"{Math.Abs(fewer)} {(fewer > 0 ? "fewer" : "more")} {(Math.Abs(fewer) == 1 ? "app opens" : "apps open")} when you sign in");
        SinceHead.Text = parts.Count == 0 ? "No changes yet" : string.Join(", ", parts);
        SinceDrive.Text = DriveThenNow(start);
    }

    private static string DriveThenNow(StartingPoint start)
    {
        var now = new DriveInfo(start.Drive).AvailableFreeSpace;
        return $"Drive {start.Drive[..2]} had {Row.Format(start.FreeBytes)} free then and has {Row.Format(now)} free now. Updates, downloads and new files change that too.";
    }

    private void OnSince(object sender, RoutedEventArgs e)
    {
        if (_scan is null || _busy) return;
        if (_start is { } start)
        {
            var now = StartupApps.Read(_scan.Apps);
            var rows = new List<(string, string)>();
            if (start.FilesDeleted > 0) rows.Add(($"{Count(start.FilesDeleted, "item")} deleted for good in this app", Row.Format(start.FileBytes)));
            rows.AddRange(_gone.Select(g => ($"{g.Name}, removed", g.Bytes > 0 ? Row.Format(g.Bytes) : "Size not known or still here")));
            rows.AddRange(start.OpensAtSignIn.Where(o => now.All(i => i.Id != o.Key || !i.On)).Select(o => (o.Value, now.Any(i => i.Id == o.Key) ? "No longer opens at sign-in" : "Not on the sign-in list now")));
            rows.AddRange(now.Where(i => i.On && !start.OpensAtSignIn.ContainsKey(i.Id)).Select(i => (i.Label, "Now opens at sign-in")));
            var bin = SystemSpace.BinSize(null);
            var waiting = bin is { Bytes: > 0 } b ? $"{Row.Format(b.Bytes)} is waiting in the Recycle Bin. It isn't counted as freed until you delete it for good." : "Your Recycle Bin is empty.";
            if (!AskWindow.Ask(this, SinceTitle.Text, $"{(rows.Count == 0 ? "Nothing has changed yet." : "This is what makes up the numbers.")} {waiting}\n\n{DriveThenNow(start)}\n\nApps use the size they had at the start, minus anything left behind. Files you delete outside this app aren't counted.",
                rows, "Start a new comparison", cancel: "Close")) return;
        }
        if (!AskWindow.Ask(this, "Start a new comparison?", "The numbers go back to zero and count from now. This can't be undone, but it only resets this comparison. Your apps, files and startup undo aren't touched.", [], "Start from now")) return;
        var problem = Before.Save(Before.Take(_scan.Apps, false));
        ShowSince();
        if (problem is not null) SinceDrive.Text = problem;
    }
}
