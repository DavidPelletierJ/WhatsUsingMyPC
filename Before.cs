using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BloatwareScan;

public sealed record AppThen(string Name, string[] Keys, string Folder, long Bytes);

// The starting point. It holds app names, install folders and sizes, plus totals for deleted files. It never holds a file's name.
public sealed record StartingPoint(DateTime When, string Drive, long FreeBytes, List<AppThen> Apps, Dictionary<string, string> OpensAtSignIn, int FilesDeleted, long FileBytes);

public sealed record Gone(string Name, long Bytes);

// Compares the PC now with the saved starting point. It only claims what it can trace to one deletion, one app or one switch.
public static class Before
{
    public static string RecordFile { get; } = Path.Combine(Path.GetDirectoryName(StartupApps.RecordFile)!, "starting-point.json");

    public static string? Save(StartingPoint start)
    {
        if (StartupApps.WhyNoChanges() is { } no) return no;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(RecordFile)!);
            var fresh = RecordFile + ".new"; // Written in full first, so a crash can't leave half a file.
            File.WriteAllText(fresh, JsonSerializer.Serialize(start, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(fresh, RecordFile, true);
            return null;
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { return $"The starting point couldn't be saved. {x.Message}"; }
    }

    // Null means the file is there but can't be read. Check Exists first to tell the two apart.
    public static StartingPoint? Load()
    {
        try { return JsonSerializer.Deserialize<StartingPoint>(File.ReadAllText(RecordFile)) is { Apps: not null, OpensAtSignIn: not null, Drive: not null } s ? s : null; }
        catch (Exception x) when (x is JsonException or IOException or UnauthorizedAccessException) { return null; }
    }

    public static bool Exists => File.Exists(RecordFile);

    // The first starting point also counts startup changes already made in this app, because their old settings were saved.
    public static StartingPoint Take(List<AppEntry> apps, bool first)
    {
        var on = StartupApps.Read(apps);
        var opens = on.Where(i => i.On).ToDictionary(i => i.Id, i => i.Label);
        if (first)
            foreach (var c in StartupApps.Load() ?? [])
                if (!c.WasOn) opens.Remove(c.Id);
                else if (on.Any(i => i.Id == c.Id)) opens[c.Id] = c.Label;
        var drive = Path.GetPathRoot(Environment.SystemDirectory)!;
        return new(DateTime.Now, drive, new DriveInfo(drive).AvailableFreeSpace, [.. apps.Select(a => new AppThen(a.Name, Keys(a), a.Folder, a.SizeBytes))], opens, 0, 0);
    }

    // Apps that were installed at the start and aren't now. Worked out fresh each time, so an app caught halfway through an update corrects itself.
    public static List<Gone> AppsGone(StartingPoint start, List<AppEntry> apps)
    {
        var keys = apps.SelectMany(Keys).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var names = apps.Select(a => Plain(a.Name)).ToHashSet();
        var folders = apps.Where(a => a.Folder.Length > 0).Select(a => a.Folder).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var bin = Bin.Read();
        var counted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var gone = new List<Gone>();
        foreach (var a in start.Apps)
        {
            // A new version or a new name is still the same app, and an unplugged drive isn't an uninstall.
            if (a.Keys.Any(keys.Contains) || names.Contains(Plain(a.Name)) || folders.Contains(a.Folder)) continue;
            if (a.Folder.Length > 0 && !Directory.Exists(Path.GetPathRoot(a.Folder))) continue;
            var bytes = a.Bytes;
            if (a.Folder.Length > 0)
            {
                if (!counted.Add(a.Folder)) bytes = 0; // Two entries for the same folder free it once.
                // Files it left behind, or that are still in the Recycle Bin, haven't been freed.
                bytes -= (Directory.Exists(a.Folder) ? Scanner.FolderSize(a.Folder) : 0) + bin.Where(i => Scanner.IsUnder(i.From, a.Folder)).Sum(i => i.Bytes);
            }
            gone.Add(new(a.Name, Math.Max(0, bytes)));
        }
        return [.. gone.OrderByDescending(g => g.Bytes)];
    }

    // Adds files deleted for good to the totals. Files from an app's folder are left out, because they count when the app goes.
    public static void Deleted(IEnumerable<BinItem> items)
    {
        if (!Exists || Load() is not { } start) return;
        var mine = items.Where(i => !start.Apps.Any(a => a.Folder.Length > 0 && Scanner.IsUnder(i.From, a.Folder))).ToList();
        if (mine.Count > 0) Save(start with { FilesDeleted = start.FilesDeleted + mine.Count, FileBytes = start.FileBytes + mine.Sum(i => i.Bytes) });
    }

    private static string[] Keys(AppEntry a) => a.Families.Count > 0 && a.IsStore ? [.. a.Families] : [.. a.Families, (a.IsEpic ? "epic|" : "program|") + a.Id];

    // The name without its version, so an update doesn't look like a different app.
    private static string Plain(string name) => Regex.Replace(Regex.Replace(name, @"\(.*?\)|\bv?\d+(\.\d+)+\b", " "), @"[\s\-]+", " ").Trim().ToLowerInvariant();
}
