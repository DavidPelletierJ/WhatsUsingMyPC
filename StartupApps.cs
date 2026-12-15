using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace BloatwareScan;

// One app that can open when you sign in. Locked is a plain reason this app won't switch it, or null if it can.
public sealed record StartupItem(string Id, string Label, string ListedAs, AppEntry? App, string Maker, string Opens, bool On, bool Everyone, string? Locked, string Key, string Value);

// What one switch looked like before this app first changed it, and what this app set it to.
public sealed record StartupChange(string Id, string Label, string Key, Dictionary<string, string?> Before, bool WasOn, bool NowOn, DateTime When);

// Turns sign-in apps on and off with the same switches Task Manager uses. It only ever writes to the switches for the
// person signed in, never to the app, its files, Windows, or anything shared by everyone on the PC.
public static class StartupApps
{
    private const string Approved = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\";
    private const string StoreState = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData\";
    private static readonly string[] StoreValues = ["State", "LastDisabledTime", "UserEnabledStartupOnce"];
    private static readonly Regex Security = new(@"\b(McAfee|Norton|Avast|AVG|Avira|Bitdefender|Kaspersky|ESET|Malwarebytes|Sophos|Trend Micro|Webroot|F-Secure|Panda Security|CrowdStrike|SentinelOne|Windows Defender|SecurityHealth)\b|SecurityHealth", RegexOptions.IgnoreCase);
    internal static readonly Regex Host = new(@"^(cmd|powershell|pwsh|wscript|cscript|mshta|rundll32|regsvr32|conhost|explorer|msiexec)\.exe$", RegexOptions.IgnoreCase);
    private static readonly string WinDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + @"\";

    // The saved settings, kept in a normal folder so undo still works after a restart or an update to this app.
    public static string RecordFile { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WhatsUsingMyPC", "startup-changes.json");

    // ---- Reading ----

    public static List<StartupItem> Read(List<AppEntry> apps)
    {
        var list = new List<StartupItem>();
        foreach (var e in Scanner.SignInEntries())
        {
            var app = Scanner.Owner(apps, e.Exe);
            var maker = app?.Publisher is { Length: > 0 } p ? p : MakerOf(e.Exe);
            list.Add(new($"{(e.Everyone ? "everyone" : "me")}|{e.List}|{e.Name}", app?.Name ?? e.Label, e.Name, app, maker, e.Opens, e.On, e.Everyone, WhyLocked(e, app, maker), Approved + e.List, e.Name));
        }
        foreach (var a in apps)
            foreach (var t in a.StoreTasks)
            {
                var key = StoreState + t.Family + @"\" + t.Task;
                using var k = Registry.CurrentUser.OpenSubKey(key);
                var state = k?.GetValue("State") as int?;
                var locked = t.Task.Length == 0 || t.Task.Contains('\\') || state is null ? "Windows hasn't set up this app's switch yet. Open the app once, then scan again."
                    : state is 3 or 4 ? "This is set by a rule on this PC, so it can't be changed here." : Protected(a, a.Publisher, a.Name);
                list.Add(new($"store|{t.Family}|{t.Task}", a.Name, t.Task, a, a.Publisher, "The app's own startup setting", state is { } s ? s is 2 or 4 : t.On, false, locked, key, "State"));
            }
        return [.. list.OrderByDescending(i => i.On).ThenBy(i => i.Label, StringComparer.CurrentCultureIgnoreCase)];
    }

    private static string? WhyLocked(SignInEntry e, AppEntry? app, string maker)
    {
        if (Protected(app, maker, e.Name + " " + e.Opens) is { } why) return why;
        if (Host.IsMatch(Path.GetFileName(e.Exe))) return "This starts through a Windows tool, so this app can't tell what it really opens. Look into it before you change it.";
        if (e.Exe.StartsWith(WinDir, StringComparison.OrdinalIgnoreCase)) return "This is part of Windows.";
        if (e.Everyone) return "This opens for everyone who uses this PC, so Windows needs an administrator to change it. The button opens the Windows page for it.";
        return null;
    }

    private static string? Protected(AppEntry? app, string maker, string words) =>
        Security.IsMatch(words) || Security.IsMatch(maker) || app is not null && Security.IsMatch(app.Name) ? "This looks like security software, so this app leaves it alone."
        : app is { Verdict: Verdict.LeaveAlone, Why: "Helps your hardware work." } ? "This helps your hardware work, so this app leaves it alone." : null;

    private static string MakerOf(string exe)
    {
        try { return File.Exists(exe) ? FileVersionInfo.GetVersionInfo(exe).CompanyName?.Trim() ?? "" : ""; } catch { return ""; }
    }

    // ---- Changing ----

    // Programs opened from inside some apps get a private copy of these settings, so a change would look right but do nothing.
    // To find out, this makes an empty file where the undo record goes, looks at where Windows really put it, and removes it.
    public static string? WhyNoChanges() => Private.Value;

    private static readonly Lazy<string?> Private = new(() =>
    {
        const string open = "Open it from File Explorer or a terminal instead.";
        try
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var probe = Path.Combine(local, $"WhatsUsingMyPC-{Guid.NewGuid():N}.tmp");
            using var file = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.DeleteOnClose);
            var length = 0;
            var inPackage = GetCurrentPackageFullName(ref length, IntPtr.Zero) != 15700;
            return inPackage || Deleter.RealPath(probe).Contains(@"\Packages\", StringComparison.OrdinalIgnoreCase)
                ? "This window was opened from inside another app, so Windows wouldn't see a change made here. " + open : null;
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { return "This app can't save an undo record on this PC, so changes are off. " + open; }
    });

    // Returns null if it worked, or a plain reason if nothing was changed.
    public static string? Switch(StartupItem item, bool on, List<AppEntry> apps)
    {
        if (WhyNoChanges() is { } no) return no;
        if (Read(apps).FirstOrDefault(i => i.Id == item.Id) is not { } now) return "It isn't on Windows' list anymore.";
        if (now.Locked is not null) return now.Locked;
        if (now.Opens != item.Opens || now.On != item.On) return "It changed since the list was made. Check it and try again.";
        if (now.On == on) return null;
        if (Load() is not { } changes) return Unreadable;

        var before = Snapshot(now);
        if (before is null) return "Windows keeps this switch in a way this app doesn't know, so it was left alone.";
        // Keep the very first setting, so undo always goes back to how it was before this app touched it.
        var first = changes.FirstOrDefault(c => c.Id == now.Id);
        if (first is not null && first.WasOn == on) return Undo(now, apps); // Back to how it started.
        changes.RemoveAll(c => c.Id == now.Id);
        changes.Add(new(now.Id, now.Label, now.Key, first?.Before ?? before, first?.WasOn ?? now.On, on, DateTime.Now));
        if (Save(changes) is { } failed) return failed; // No saved setting, no change.

        var after = new Dictionary<string, string?>(before);
        if (now.Id.StartsWith("store|"))
        {
            after["State"] = "d:" + (on ? 2 : 1);
            if (on) after["UserEnabledStartupOnce"] = "d:1";
            else after["LastDisabledTime"] = "d:" + (int)DateTimeOffset.Now.ToUnixTimeSeconds();
        }
        else
        {
            // 12 bytes: the first says on (even) or off (odd), the last eight say when it was turned off.
            var bytes = before[now.Value] is { } old && Convert.FromHexString(old[2..]) is { Length: 12 } b ? b : new byte[] { 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
            bytes[0] = (byte)(on ? bytes[0] & ~1 : bytes[0] | 1);
            BitConverter.GetBytes(on ? 0L : DateTime.Now.ToFileTime()).CopyTo(bytes, 4);
            after[now.Value] = "b:" + Convert.ToHexString(bytes);
        }
        var problem = Write(now, after) ?? (Read(apps).FirstOrDefault(i => i.Id == now.Id)?.On == on ? null : "Windows didn't keep the change.");
        if (problem is not null)
        {
            Write(now, before);
            changes.RemoveAll(c => c.Id == now.Id);
            if (first is not null) changes.Add(first);
            Save(changes);
        }
        return problem;
    }

    // Puts the switch back exactly how it was, including having no saved setting at all.
    public static string? Undo(StartupItem item, List<AppEntry> apps)
    {
        if (WhyNoChanges() is { } no) return no;
        if (Load() is not { } changes) return Unreadable;
        if (changes.FirstOrDefault(c => c.Id == item.Id) is not { } change) return "There's no saved setting to go back to.";
        if (Read(apps).FirstOrDefault(i => i.Id == item.Id) is not { } now) return "It isn't on Windows' list anymore.";
        if (now.Everyone || now.Key != change.Key) return "The saved setting doesn't match this app, so nothing was changed.";
        if (Write(now, change.Before) is { } failed) return failed;
        if (Read(apps).FirstOrDefault(i => i.Id == item.Id)?.On != change.WasOn) return "Windows didn't keep the change.";
        changes.RemoveAll(c => c.Id == item.Id);
        return Save(changes);
    }

    private static Dictionary<string, string?>? Snapshot(StartupItem item)
    {
        using var k = Registry.CurrentUser.OpenSubKey(item.Key);
        var all = new Dictionary<string, string?>();
        foreach (var name in item.Id.StartsWith("store|") ? StoreValues : [item.Value])
            switch (k?.GetValue(name))
            {
                case null: all[name] = null; break;
                case byte[] b: all[name] = "b:" + Convert.ToHexString(b); break;
                case int d: all[name] = "d:" + d; break;
                default: return null;
            }
        return all;
    }

    private static string? Write(StartupItem item, Dictionary<string, string?> values)
    {
        var store = item.Id.StartsWith("store|");
        if (item.Everyone || !item.Key.StartsWith(store ? StoreState : Approved) || values.Keys.Any(v => store ? !StoreValues.Contains(v) : v != item.Value)) return "That isn't a startup switch, so nothing was changed.";
        try
        {
            using var k = store ? Registry.CurrentUser.OpenSubKey(item.Key, true) : Registry.CurrentUser.CreateSubKey(item.Key, true);
            if (k is null) return "Windows doesn't have a switch for this anymore.";
            foreach (var (name, value) in values)
                if (value is null) k.DeleteValue(name, false);
                else if (value.StartsWith("b:")) k.SetValue(name, Convert.FromHexString(value[2..]), RegistryValueKind.Binary);
                else k.SetValue(name, int.Parse(value[2..]), RegistryValueKind.DWord);
            return null;
        }
        catch (Exception x) when (x is UnauthorizedAccessException or IOException or System.Security.SecurityException) { return $"Windows wouldn't allow the change. {x.Message}"; }
    }

    // ---- The saved settings ----

    private static readonly string Unreadable = $"The saved settings used for undo can't be read, so nothing was changed. They're in {RecordFile}";

    // Null means the file is there but can't be read. It's never written over in that case.
    public static List<StartupChange>? Load()
    {
        try { return File.Exists(RecordFile) ? JsonSerializer.Deserialize<List<StartupChange>>(File.ReadAllText(RecordFile)) : []; }
        catch (Exception x) when (x is JsonException or IOException or UnauthorizedAccessException) { return null; }
    }

    private static string? Save(List<StartupChange> changes)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(RecordFile)!);
            var fresh = RecordFile + ".new"; // Written in full first, so a crash can't leave half a file.
            File.WriteAllText(fresh, JsonSerializer.Serialize(changes, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(fresh, RecordFile, true);
            return null;
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { return $"The undo setting couldn't be saved, so nothing was changed. {x.Message}"; }
    }

    [DllImport("kernel32.dll")] private static extern int GetCurrentPackageFullName(ref int length, IntPtr name);
}
