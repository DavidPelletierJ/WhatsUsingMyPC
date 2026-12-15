using System.IO;

namespace BloatwareScan;

// Windows files and apps that Windows can do without. This is a short list of known places, never a guess:
// anything that isn't named here can't be removed from this page.
public static class Extras
{
    public const int OldDays = 7; // Newer files may still be in use.

    // Windows apps that nothing else depends on. Drivers, sign-in parts, the Store, Terminal and Game Bar are left out on purpose.
    private static readonly HashSet<string> OptionalApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft.WindowsFeedbackHub", "Microsoft.MicrosoftSolitaireCollection", "Clipchamp.Clipchamp", "Microsoft.GetHelp", "Microsoft.Getstarted", "microsoft.windowscommunicationsapps",
        "Microsoft.OutlookForWindows", "MSTeams", "Microsoft.YourPhone", "Microsoft.ZuneVideo", "Microsoft.ZuneMusic", "Microsoft.People", "Microsoft.BingSearch", "Microsoft.BingNews",
        "Microsoft.BingWeather", "Microsoft.WindowsMaps", "Microsoft.Todos", "Microsoft.MicrosoftStickyNotes", "Microsoft.PowerAutomateDesktop", "MicrosoftCorporationII.QuickAssist",
        "Microsoft.WindowsAlarms", "Microsoft.WindowsCamera", "Microsoft.WindowsSoundRecorder", "Microsoft.Paint", "Microsoft.Windows.Photos", "Microsoft.WindowsCalculator",
        "Microsoft.WindowsNotepad", "Microsoft.ScreenSketch", "Microsoft.GamingApp"
    };
    private sealed record Place(string Title, string[] Folders, string Advice);

    private static Place[] Places()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return
        [
            new("Old temporary files", [Path.Combine(local, "Temp")], "Working files that Windows and your programs left behind. Only ones that haven't changed in 7 days are included."),
            new("Old crash reports", [Path.Combine(local, "CrashDumps"), Path.Combine(local, @"Microsoft\Windows\WER\ReportArchive"), Path.Combine(local, @"Microsoft\Windows\WER\ReportQueue")], "Records Windows keeps when a program crashes. Keep them if you're still working out why something crashed."),
            new("Old graphics cache", [Path.Combine(local, "D3DSCache")], "Saved graphics work that Windows makes again when it's needed. A game may take longer to load the first time.")
        ];
    }

    public static List<BigItem> Find(List<AppEntry> apps, CancellationToken stop)
    {
        var found = new List<BigItem>();
        foreach (var p in Places())
        {
            var items = Targets(p.Title, stop);
            var folder = p.Folders.FirstOrDefault(Directory.Exists) ?? "";
            if (items.Sum(i => i.Bytes) is >= 1 << 20 and var bytes) found.Add(new(folder, true, bytes, items.Max(i => i.Changed), "Windows files", p.Advice, p.Title, "extras"));
        }
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        const string settings = "Windows has to remove these itself. The button opens its Storage page, where you can choose what to clear.";
        foreach (var (title, folder) in new[] { ("Windows Update downloads", Path.Combine(windows, @"SoftwareDistribution\Download")), ("Previous version of Windows", Path.GetPathRoot(windows) + "Windows.old") })
            if (Directory.Exists(folder) && Deleter.Look(folder) is { Bytes: >= 1 << 20 } c) found.Add(new(folder, true, c.Bytes, c.Changed, "Windows files", settings, title, "storage"));
        foreach (var a in apps.Where(a => a.CameWithWindows && a.Verdict != Verdict.LeaveAlone && a.Families.Any(f => OptionalApps.Contains(f.Split('_')[0]))))
            found.Add(new(a.Folder, true, a.SizeBytes, a.LastOpened ?? default, "Windows app", a.Why.StartsWith("Not on either list") ? "This came with Windows, and Windows can run without it. Only you can say if you use it." : a.Why, a.Name, "uninstall"));
        return [.. found.OrderByDescending(f => f.Bytes)];
    }

    // The exact files and folders that would be moved, worked out again each time.
    public static List<(string Path, long Bytes, DateTime Changed)> Targets(string title, CancellationToken stop = default)
    {
        var list = new List<(string, long, DateTime)>();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) + @"\";
        foreach (var folder in Places().First(p => p.Title == title).Folders)
        {
            if (folder.Length == 0 || !Directory.Exists(folder)) continue;
            var real = Deleter.RealPath(Path.GetFullPath(folder).TrimEnd('\\'));
            if (!real.StartsWith(home, StringComparison.OrdinalIgnoreCase)) continue; // Not where it should be, so leave it alone.
            foreach (var item in new DirectoryInfo(real).EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            {
                stop.ThrowIfCancellationRequested();
                try
                {
                    var c = Deleter.Look(item.FullName);
                    var changed = c.Changed > item.LastWriteTime ? c.Changed : item.LastWriteTime;
                    if (!c.SomeUnreadable && changed < DateTime.Now.AddDays(-OldDays) && item.CreationTime < DateTime.Now.AddDays(-OldDays)) list.Add((item.FullName, c.Bytes, changed));
                }
                catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
            }
        }
        return list;
    }

    // Moves only what the person was shown and said yes to, and only if it still passes every check.
    public static Task<(int Moved, int Left, long Bytes, string? Problem)> Recycle(string title, HashSet<string> approved) => Deleter.OnOwnThread(() =>
    {
        var items = Targets(title).Where(i => approved.Contains(i.Path)).ToList();
        if (items.Count == 0) return (0, 0, 0L, "There's nothing old enough left to move.");
        if (Deleter.WhyNotBin(items[0].Path, items.Sum(i => i.Bytes)) is { } full) return (0, items.Count, 0L, full);
        var (moved, bytes) = (0, 0L);
        foreach (var i in items)
            try { if (Deleter.Move(i.Path) is null) { moved++; bytes += i.Bytes; } } catch { /* In use or protected. It stays where it is. */ }
        return (moved, items.Count - moved, bytes, (string?)null);
    });
}
