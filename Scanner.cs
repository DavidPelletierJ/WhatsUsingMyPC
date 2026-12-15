using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Win32;

namespace BloatwareScan;

// READ ONLY. Nothing in this file writes to the registry, deletes a file, stops a program or starts one.

public enum Verdict { Likely, YourCall, LeaveAlone }
public enum Category { Games, Unused, Bloatware, Other }
public enum SizeKind { Measured, AtLeast, Reported, Unknown }

public sealed class AppEntry
{
    public required string Name { get; init; }
    public required string Id { get; init; }
    public string Publisher { get; init; } = "";
    public string Version { get; init; } = "";
    public bool IsStore { get; init; }
    public bool IsHelper { get; init; }
    public bool CameWithWindows { get; init; }
    public string Folder { get; set; } = "";
    public bool FolderIsGuess { get; init; }
    public string DataFolder { get; init; } = "";
    public List<string> Families { get; } = []; // Store package families that belong to this app
    public string SteamId { get; init; } = "";
    public bool IsEpic { get; init; }
    public UninstallEntry? Entry { get; init; } // Where Windows lists it, for desktop programs
    public bool IsGame { get; set; }
    public bool RunningNow { get; set; }
    public DateTime? LastOpened { get; set; }
    public string LastOpenedSource { get; set; } = "";
    public Category Category { get; set; } = Category.Other;

    public void Opened(DateTime when, string source)
    {
        if (when > DateTime.Now.AddDays(1) || when.Year < 2010 || when <= LastOpened) return;
        (LastOpened, LastOpenedSource) = (when, source);
    }
    public Verdict Verdict { get; set; }
    public string Why { get; set; } = "";
    public long SizeBytes { get; set; }
    public SizeKind SizeKind { get; set; } = SizeKind.Unknown;
    public List<string> StartsWithWindows { get; } = [];
    public List<string> StartupTurnedOff { get; } = [];
    public List<StoreTask> StoreTasks { get; } = [];
}

public sealed record UninstallEntry(RegistryHive Hive, RegistryView View, string Key);

// A Store app's own "open when I sign in" setting.
public sealed record StoreTask(string Family, string Task, bool On);

// One program on Windows' sign-in lists. List is the name of Windows' matching on/off list.
public sealed record SignInEntry(bool Everyone, string List, string Name, string Label, string Opens, string Exe, bool On);

public sealed record ScanResult(List<AppEntry> Apps, List<string> UnmatchedStartup, int WindowsParts, int HiddenEntries, int Helpers, int UnusedAfterDays, double Seconds);

public sealed class Rules
{
    private sealed record Rule(string? Id, string? Name, string Why)
    {
        private readonly Regex? _id = Id is null ? null : new Regex("^" + Regex.Escape(Id).Replace("\\*", ".*") + "$", RegexOptions.IgnoreCase);
        private readonly Regex? _name = Name is null ? null : new Regex(Name, RegexOptions.IgnoreCase);
        public bool Matches(AppEntry a) => a.IsStore ? _id?.IsMatch(a.Id) == true : _name?.IsMatch(a.Name) == true;
    }
    private sealed record RuleFile(string About, int UnusedAfterDays, Rule[] LeaveAlone, Rule[] Likely, Rule[] YourCall, Rule[] Games, Rule[] NotGames, string DefaultWhy);
    private readonly RuleFile _file;

    public int UnusedAfterDays => _file.UnusedAfterDays;

    // Each app lands in exactly one category, so no storage is counted twice.
    public void Sort(AppEntry a)
    {
        if (_file.NotGames.Any(r => r.Matches(a))) a.IsGame = false;
        else if (_file.Games.Any(r => r.Matches(a))) a.IsGame = true;
        a.Category = a.Verdict == Verdict.Likely ? Category.Bloatware
            : a.IsGame ? Category.Games
            : a.Verdict == Verdict.YourCall && !a.RunningNow && a.LastOpened < DateTime.Now.AddDays(-UnusedAfterDays) ? Category.Unused
            : Category.Other;
    }

    public Rules()
    {
        using var s = typeof(Rules).Assembly.GetManifestResourceStream("rules.json")!;
        _file = JsonSerializer.Deserialize<RuleFile>(s, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }

    public void Judge(AppEntry a)
    {
        foreach (var (rules, verdict) in new[] { (_file.LeaveAlone, Verdict.LeaveAlone), (_file.Likely, Verdict.Likely), (_file.YourCall, Verdict.YourCall) })
            foreach (var r in rules)
                if (r.Matches(a)) { a.Verdict = verdict; a.Why = r.Why; return; }
        a.Verdict = Verdict.YourCall;
        a.Why = _file.DefaultWhy;
    }
}

public static class Scanner
{
    private const string Repo = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";
    private const string StoreState = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData";
    private const string CameWith = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Appx\AppxAllUserStore\Applications";
    internal const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string Approved = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\";
    private static readonly string WinDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    public static ScanResult Run(IProgress<string>? progress = null)
    {
        var clock = Stopwatch.StartNew();
        progress?.Report("Reading Store apps");
        var apps = StoreApps(out var windowsParts);
        progress?.Report("Reading desktop programs");
        apps.AddRange(DesktopApps(out var hidden));
        AddEpic(apps);
        // Some desktop programs also register a small Store package. Fold it into the program so it isn't listed twice.
        var helpers = 0;
        foreach (var h in apps.Where(a => a.IsHelper).ToList())
        {
            var owner = apps.FirstOrDefault(a => !a.IsStore && a.Folder.Length > 0 && (IsUnder(h.Folder, a.Folder) || IsUnder(a.Folder, h.Folder)));
            if (owner is null) continue;
            owner.StartsWithWindows.AddRange(h.StartsWithWindows);
            owner.StartupTurnedOff.AddRange(h.StartupTurnedOff);
            owner.StoreTasks.AddRange(h.StoreTasks);
            owner.Families.AddRange(h.Families);
            apps.Remove(h);
            helpers++;
        }
        // A guessed folder that another program also uses tells us nothing about either one.
        foreach (var a in apps.Where(a => a.FolderIsGuess && apps.Any(b => b != a && b.Folder.Equals(a.Folder, StringComparison.OrdinalIgnoreCase))).ToList()) a.Folder = "";
        progress?.Report("Checking what starts with Windows");
        var unmatched = Startup(apps);
        progress?.Report("Checking when apps were last opened");
        SpotGames(apps);
        Usage.Read(apps);
        var rules = new Rules();
        foreach (var a in apps) { rules.Judge(a); rules.Sort(a); }
        var done = 0;
        var whole = new System.Collections.Concurrent.ConcurrentDictionary<AppEntry, long>();
        var inside = new Dictionary<AppEntry, long>();
        Parallel.ForEach(apps, new ParallelOptions { MaxDegreeOfParallelism = 4 }, a =>
        {
            Measure(a);
            whole[a] = a.SizeBytes;
            progress?.Report($"Measuring storage, {Interlocked.Increment(ref done)} of {apps.Count}");
        });
        // Steam's folder holds its games, so take each listed app inside another app's folder out of the outer app's size.
        var measured = apps.Where(a => a.Folder.Length > 0 && a.SizeKind is SizeKind.Measured or SizeKind.AtLeast).ToList();
        foreach (var inner in measured.OrderByDescending(a => a.Folder.Length).DistinctBy(a => a.Folder.ToLowerInvariant()))
            foreach (var outer in measured.Where(o => o.Folder.Length < inner.Folder.Length && IsUnder(inner.Folder, o.Folder)).GroupBy(o => o.Folder.Length).MaxBy(g => g.Key) ?? Enumerable.Empty<AppEntry>())
                inside[outer] = inside.GetValueOrDefault(outer) + whole[inner];
        foreach (var (a, bytes) in inside) a.SizeBytes = Math.Max(0, a.SizeBytes - bytes);
        return new(apps.OrderBy(a => a.Verdict).ThenByDescending(a => a.SizeBytes).ToList(), unmatched, windowsParts, hidden, helpers, rules.UnusedAfterDays, clock.Elapsed.TotalSeconds);
    }

    // ---- Store apps ----

    private static List<AppEntry> StoreApps(out int windowsParts)
    {
        var found = new List<AppEntry>();
        windowsParts = 0;
        using var repo = Registry.CurrentUser.OpenSubKey(Repo);
        if (repo is null) return found;
        var cameWith = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var k = Registry.LocalMachine.OpenSubKey(CameWith))
            foreach (var n in k?.GetSubKeyNames() ?? []) if (Family(n) is { } f) cameWith.Add(f);

        // Windows keeps records of old versions, so take the newest one whose folder still exists.
        var newest = repo.GetSubKeyNames()
            .Select(full => (full, family: Family(full), version: PackageVersion(full)))
            .Where(p => p.family is not null)
            .GroupBy(p => p.family!, StringComparer.OrdinalIgnoreCase);
        foreach (var group in newest)
            foreach (var (full, family, version) in group.OrderByDescending(p => p.version))
            {
                using var key = repo.OpenSubKey(full);
                if (key?.GetValue("PackageRootFolder") is not string root) continue;
                // A helper package points at a desktop program's folder and keeps its own manifest in WindowsApps.
                var own = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps", full);
                var helper = !File.Exists(Path.Combine(root, "AppxManifest.xml")) && File.Exists(Path.Combine(own, "AppxManifest.xml"));
                XElement manifest;
                try { manifest = XElement.Load(Path.Combine(helper ? own : root, "AppxManifest.xml")); } catch { continue; }
                string? Prop(string n) => manifest.Elements().FirstOrDefault(e => e.Name.LocalName == "Properties")?.Elements().FirstOrDefault(e => e.Name.LocalName == n)?.Value;
                if (Prop("Framework") == "true" || Prop("ResourcePackage") == "true") continue;
                if (IsUnder(root, WinDir)) { windowsParts++; break; }
                var id = full.Split('_')[0];
                var name = Resolve(key.GetValue("DisplayName") as string ?? Prop("DisplayName"), full, id) ?? id;
                var app = new AppEntry
                {
                    Name = name, Id = id, IsStore = true, IsHelper = helper, Version = version.ToString(), Folder = root,
                    Publisher = Resolve(Prop("PublisherDisplayName"), full, id) ?? "",
                    CameWithWindows = cameWith.Contains(family!),
                    DataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages", family!)
                };
                app.Families.Add(family!);
                app.IsGame = File.Exists(Path.Combine(root, "MicrosoftGame.config"));
                foreach (var task in manifest.Descendants().Where(e => e.Name.LocalName == "StartupTask"))
                {
                    var taskId = (string?)task.Attribute("TaskId") ?? "";
                    using var state = Registry.CurrentUser.OpenSubKey($@"{StoreState}\{family}\{taskId}");
                    var on = state?.GetValue("State") is int s ? s is 2 or 4 : (string?)task.Attribute("Enabled") == "true";
                    (on ? app.StartsWithWindows : app.StartupTurnedOff).Add("App startup setting");
                    app.StoreTasks.Add(new(family!, taskId, on));
                }
                found.Add(app);
                break;
            }
        return found;
    }

    private static string? Family(string full)
    {
        var p = full.Split('_');
        return p.Length == 5 ? p[0] + "_" + p[4] : null;
    }

    private static Version PackageVersion(string full) => Version.TryParse(full.Split('_')[1], out var v) ? v : new Version(0, 0);

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int SHLoadIndirectString(string source, StringBuilder output, int size, IntPtr reserved);

    private static string? Resolve(string? text, string full, string id)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (text.StartsWith('@')) return Load(text);
        if (!text.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase)) return text;
        var key = text["ms-resource:".Length..];
        string[] tries = key.StartsWith("//") ? [text] : [$"ms-resource://{id}/Resources/{key.TrimStart('/')}", $"ms-resource://{id}/{key.TrimStart('/')}"];
        return tries.Select(t => Load($"@{{{full}?{t}}}")).FirstOrDefault(t => t is not null);

        static string? Load(string source)
        {
            var sb = new StringBuilder(512);
            return SHLoadIndirectString(source, sb, sb.Capacity, IntPtr.Zero) == 0 && sb.Length > 0 ? sb.ToString() : null;
        }
    }

    // ---- Desktop programs ----

    private static List<AppEntry> DesktopApps(out int hidden)
    {
        var found = new Dictionary<string, AppEntry>(StringComparer.OrdinalIgnoreCase);
        hidden = 0;
        foreach (var (hive, view) in new[] { (RegistryHive.LocalMachine, RegistryView.Registry64), (RegistryHive.LocalMachine, RegistryView.Registry32), (RegistryHive.CurrentUser, RegistryView.Default) })
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, view);
            using var list = baseKey.OpenSubKey(Uninstall);
            foreach (var sub in list?.GetSubKeyNames() ?? [])
            {
                using var k = list!.OpenSubKey(sub);
                var name = (k?.GetValue("DisplayName") as string)?.Trim();
                if (k is null || string.IsNullOrEmpty(name)) continue;
                // The same entries Windows leaves out of its own list: components, updates and anything with no uninstaller.
                if (k.GetValue("SystemComponent") is 1 || k.GetValue("ParentKeyName") is string { Length: > 0 } || k.GetValue("UninstallString") is not string uninstall) { hidden++; continue; }
                var version = k.GetValue("DisplayVersion") as string ?? "";
                var steam = Regex.Match(uninstall, @"steam://uninstall/(\d+)", RegexOptions.IgnoreCase);
                var folder = Clean(k.GetValue("InstallLocation") as string);
                DateTime? played = null;
                if (steam.Success)
                {
                    var record = SteamRecord(FolderOf(uninstall), steam.Groups[1].Value);
                    if (!Usable(folder)) folder = record.Folder;
                    played = record.Played;
                }
                var guess = !Usable(folder);
                // With no folder given, the program's own icon or uninstaller is the best clue to where it lives.
                if (guess && !steam.Success)
                {
                    var icon = ExeFrom(k.GetValue("DisplayIcon") as string);
                    folder = icon.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(icon)! : "";
                    if (!Usable(folder)) folder = FolderOf(uninstall);
                }
                var app = new AppEntry
                {
                    Name = name, Id = sub, Version = version, Entry = new(hive, view, sub), Publisher = (k.GetValue("Publisher") as string)?.Trim() ?? "",
                    Folder = Usable(folder) ? folder : "", FolderIsGuess = guess,
                    SteamId = steam.Groups[1].Value,
                    IsGame = steam.Success || Regex.IsMatch(uninstall, @"uplay://uninstall|RiotClientServices\.exe.*--uninstall-product|Battle\.net.*--uid=|Rockstar Games\\Launcher\\Launcher\.exe.*-uninstall=", RegexOptions.IgnoreCase),
                    SizeBytes = k.GetValue("EstimatedSize") is int kb ? (uint)kb * 1024L : 0
                };
                if (played is { } when) app.Opened(when, "Steam");
                found.TryAdd(name + "|" + version, app);
            }
        }
        return [.. found.Values];
    }

    // Steam keeps its own record of where each game is, including on other drives.
    private static (string Folder, DateTime? Played) SteamRecord(string steam, string game)
    {
        try
        {
            var libraries = Regex.Matches(File.ReadAllText(Path.Combine(steam, "steamapps", "libraryfolders.vdf")), "\"path\"\\s+\"([^\"]+)\"").Select(m => m.Groups[1].Value.Replace(@"\\", @"\"));
            foreach (var lib in libraries)
            {
                var record = Path.Combine(lib, "steamapps", $"appmanifest_{game}.acf");
                if (!File.Exists(record)) continue;
                var text = File.ReadAllText(record);
                if (Regex.Match(text, "\"installdir\"\\s+\"([^\"]+)\"") is not { Success: true } m) continue;
                var played = Regex.Match(text, "\"LastPlayed\"\\s+\"([1-9]\\d+)\"");
                return (Path.Combine(lib, "steamapps", "common", m.Groups[1].Value),
                    played.Success ? DateTimeOffset.FromUnixTimeSeconds(long.Parse(played.Groups[1].Value)).LocalDateTime : null);
            }
        }
        catch { }
        return ("", null);
    }

    // Epic doesn't add its games to Windows' list of installed apps, so they come from the Epic launcher's own records.
    private static void AddEpic(List<AppEntry> apps)
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"Epic\EpicGamesLauncher\Data\Manifests");
        foreach (var f in Directory.Exists(dir) ? Directory.GetFiles(dir, "*.item") : [])
        {
            try
            {
                using var j = JsonDocument.Parse(File.ReadAllText(f));
                string Get(string key) => j.RootElement.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                var folder = Clean(Get("InstallLocation").Replace('/', '\\'));
                // Extra content has no program of its own and shares its game's folder.
                if (Get("LaunchExecutable").Length == 0 || !Usable(folder)) continue;
                var isGame = j.RootElement.TryGetProperty("AppCategories", out var c) && c.EnumerateArray().Any(x => x.GetString() == "games");
                if (apps.FirstOrDefault(a => a.Folder.Equals(folder, StringComparison.OrdinalIgnoreCase)) is { } known) { known.IsGame |= isGame; continue; }
                apps.Add(new AppEntry { Name = Get("DisplayName"), Id = Get("AppName"), Version = Get("AppVersionString"), Folder = folder, IsGame = isGame, IsEpic = true });
            }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException or JsonException) { /* Skip a record that can't be read. */ }
        }
    }

    // Some game stores leave their own files in the game's folder.
    private static void SpotGames(List<AppEntry> apps)
    {
        foreach (var a in apps.Where(a => !a.IsGame && !a.IsStore && a.Folder.Length > 0))
            a.IsGame = File.Exists(Path.Combine(a.Folder, @"__Installer\installerdata.xml"))
                || Directory.EnumerateFiles(a.Folder, "goggame-*.info").Any();
    }

    // The deepest matching folder wins, so a launcher doesn't claim the programs inside it.
    internal static AppEntry? Owner(List<AppEntry> apps, string file) =>
        file.Length == 0 ? null : apps.Where(a => a.Folder.Length > 0 && IsUnder(file, a.Folder)).MaxBy(a => a.Folder.Length);

    private static string Clean(string? path) => Environment.ExpandEnvironmentVariables(path ?? "").Trim().Trim('"').TrimEnd('\\');

    private static string FolderOf(string? command)
    {
        var exe = ExeFrom(command);
        return exe.Length == 0 ? "" : Path.GetDirectoryName(exe) ?? "";
    }

    private static string ExeFrom(string? command)
    {
        var c = Environment.ExpandEnvironmentVariables(command ?? "").Trim();
        if (c.StartsWith(@"\??\")) c = c[4..];
        if (c.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase)) c = WinDir + c[11..];
        var m = Regex.Match(c, "^\"([^\"]+)\"|^(.+?\\.(?:exe|ico|dll|sys))", RegexOptions.IgnoreCase);
        var path = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
        return Path.IsPathFullyQualified(path) ? path : "";
    }

    // A folder only counts as an app's own if it isn't shared by many programs.
    private static bool Usable(string folder)
    {
        if (folder.Length < 4 || !Path.IsPathFullyQualified(folder) || !Directory.Exists(folder) || IsUnder(folder, WinDir)) return false;
        string[] shared = [
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)];
        if (shared.Any(s => s.Equals(folder, StringComparison.OrdinalIgnoreCase))) return false;
        return !Regex.IsMatch(folder, @"\\(Package Cache|InstallShield Installation Information|Installer2)(\\|$)", RegexOptions.IgnoreCase);
    }

    internal static bool IsUnder(string path, string folder) =>
        path.Equals(folder, StringComparison.OrdinalIgnoreCase) || path.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    // ---- What starts with Windows ----

    private static List<string> Startup(List<AppEntry> apps)
    {
        var unmatched = new List<string>();
        void Add(string label, string exe, string how, bool on)
        {
            var owner = Owner(apps, exe);
            if (owner is not null) { var l = on ? owner.StartsWithWindows : owner.StartupTurnedOff; if (!l.Contains(how)) l.Add(how); }
            else if (on && !(exe.Length > 0 && (IsUnder(exe, WinDir) || exe.Contains(@"\Microsoft\Windows Defender\", StringComparison.OrdinalIgnoreCase)))) unmatched.Add(label);
        }

        foreach (var e in SignInEntries()) Add(e.Label, e.Exe, "Opens when you sign in", e.On);
        using var services = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
        foreach (var n in services?.GetSubKeyNames() ?? [])
        {
            using var s = services!.OpenSubKey(n);
            if (s?.GetValue("Start") is 2 && s.GetValue("Type") is int type && (type & 0x30) != 0)
                Add((s.GetValue("DisplayName") as string is { } d && !d.StartsWith('@') ? d : n) + " (service)", ExeFrom(s.GetValue("ImagePath") as string), "Runs a background service", true);
        }
        return [.. unmatched.Distinct().Order()];
    }

    // Everything on Windows' sign-in lists: two kinds of list, each for this person and for everyone.
    internal static List<SignInEntry> SignInEntries()
    {
        var list = new List<SignInEntry>();
        foreach (var (hive, view, approved) in new[] {
            (RegistryHive.CurrentUser, RegistryView.Default, "Run"), (RegistryHive.LocalMachine, RegistryView.Registry64, "Run"), (RegistryHive.LocalMachine, RegistryView.Registry32, "Run32") })
        {
            using var b = RegistryKey.OpenBaseKey(hive, view);
            using var run = b.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run");
            foreach (var n in run?.GetValueNames() ?? [])
                if (n.Length > 0 && run!.GetValue(n) as string is { Length: > 0 } command) list.Add(new(hive == RegistryHive.LocalMachine, approved, n, n, command, ExeFrom(command), TurnedOn(hive, approved, n)));
        }
        foreach (var (folder, hive) in new[] { (Environment.SpecialFolder.Startup, RegistryHive.CurrentUser), (Environment.SpecialFolder.CommonStartup, RegistryHive.LocalMachine) })
        {
            var dir = Environment.GetFolderPath(folder);
            if (!Directory.Exists(dir)) continue;
            foreach (var f in Directory.EnumerateFiles(dir).Where(f => !f.EndsWith("desktop.ini", StringComparison.OrdinalIgnoreCase)))
            {
                var target = f.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ? ShortcutTarget(f) : f;
                list.Add(new(hive == RegistryHive.LocalMachine, "StartupFolder", Path.GetFileName(f), Path.GetFileNameWithoutExtension(f), target.Length > 0 ? target : f, target, TurnedOn(hive, "StartupFolder", Path.GetFileName(f))));
            }
        }
        return list;
    }

    // Which program file each background service runs, by file name. Names used by two different files are left out.
    internal static Dictionary<string, string> ServicePrograms()
    {
        using var services = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in services?.GetSubKeyNames() ?? [])
        {
            using var s = services!.OpenSubKey(n);
            if (s?.GetValue("Type") is int type && (type & 0x30) != 0 && ExeFrom(s.GetValue("ImagePath") as string) is { Length: > 0 } exe) paths.Add(exe);
        }
        return paths.GroupBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
    }

    // Task Manager's on/off switch: an odd first byte means turned off.
    private static bool TurnedOn(RegistryHive hive, string list, string name)
    {
        using var b = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        using var k = b.OpenSubKey(Approved + list);
        return k?.GetValue(name) is not byte[] { Length: > 0 } v || (v[0] & 1) == 0;
    }

    internal static string ShortcutTarget(string lnk)
    {
        try
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
            return (string)shell.CreateShortcut(lnk).TargetPath; // Opens the shortcut to read it. Nothing is saved.
        }
        catch { return ""; }
    }

    // ---- Storage ----

    private static void Measure(AppEntry a)
    {
        var reported = a.SizeBytes;
        var bytes = a.Folder.Length > 0 ? FolderSize(a.Folder) : 0;
        if (a.IsStore && Directory.Exists(a.DataFolder)) bytes += FolderSize(a.DataFolder);
        if (bytes > 0 && !a.FolderIsGuess) { a.SizeBytes = bytes; a.SizeKind = SizeKind.Measured; }
        else if (reported > 0) { a.SizeBytes = reported; a.SizeKind = SizeKind.Reported; }
        else if (bytes > 0) { a.SizeBytes = bytes; a.SizeKind = SizeKind.AtLeast; }
        else { a.SizeBytes = 0; a.SizeKind = SizeKind.Unknown; }
    }

    internal static long FolderSize(string folder)
    {
        try
        {
            // Skips links, so nothing outside the folder is counted.
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            return new DirectoryInfo(folder).EnumerateFiles("*", options).Sum(f => { try { return f.Length; } catch { return 0; } });
        }
        catch { return 0; }
    }

    // Programs can share a folder, so count each folder once.
    public static long Total(IEnumerable<AppEntry> apps) =>
        apps.DistinctBy(a => a.Folder.Length > 0 ? a.Folder.ToLowerInvariant() : a.Id + a.Name).Sum(a => a.SizeBytes);
}
