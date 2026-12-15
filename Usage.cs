using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace BloatwareScan;

// READ ONLY. Works out when each app was last opened from Windows' own record of things opened
// from the Start menu, taskbar, desktop or File Explorer (the "UserAssist" list).
// It can't see an app that was only ever opened by another program, which is why the window says "No record", never "Unused".
public static partial class Usage
{
    private const string Opened = @"Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist";

    public static void Read(List<AppEntry> apps)
    {
        var targets = AppIdTargets();
        using var root = Registry.CurrentUser.OpenSubKey(Opened);
        foreach (var list in root?.GetSubKeyNames() ?? [])
        {
            using var k = root!.OpenSubKey(list + @"\Count");
            foreach (var coded in k?.GetValueNames() ?? [])
            {
                if (k!.GetValue(coded) is not byte[] { Length: >= 68 } v) continue;
                var ticks = BitConverter.ToInt64(v, 60);
                if (ticks <= 0) continue;
                var name = Decode(coded);
                if (name.StartsWith("UEME_")) continue; // Windows' own bookkeeping, not an app.
                var app = Find(apps, name, targets);
                if (app is null) continue;
                try { app.Opened(DateTime.FromFileTime(ticks), "Windows"); } catch (ArgumentOutOfRangeException) { }
            }
        }
        foreach (var p in Process.GetProcesses())
            using (p)
                try { if (Scanner.Owner(apps, p.MainModule?.FileName ?? "") is { } a) a.RunningNow = true; } catch { /* Windows doesn't let us look at this one. */ }
    }

    private static AppEntry? Find(List<AppEntry> apps, string name, Dictionary<string, string> targets)
    {
        if (name.Contains('!') && !name.Contains('\\'))
        {
            var family = name[..name.IndexOf('!')];
            return apps.FirstOrDefault(a => a.Families.Contains(family, StringComparer.OrdinalIgnoreCase));
        }
        var path = name.Contains('\\') ? Expand(name) : targets.GetValueOrDefault(name, "");
        if (path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) path = File.Exists(path) ? Scanner.ShortcutTarget(path) : "";
        if (Setup().IsMatch(Path.GetFileName(path))) return null; // Running an installer isn't using the app.
        if (StorePath().Match(path) is { Success: true } m)
        {
            var family = m.Groups[1].Value + "_" + m.Groups[2].Value;
            return apps.FirstOrDefault(a => a.Families.Contains(family, StringComparer.OrdinalIgnoreCase));
        }
        return Scanner.Owner(apps, path);
    }

    [GeneratedRegex(@"^(unins|uninstall|setup|install|update)", RegexOptions.IgnoreCase)]
    private static partial Regex Setup();
    [GeneratedRegex(@"\\WindowsApps\\([^\\_]+)_[^\\]*_([^\\_]+)\\", RegexOptions.IgnoreCase)]
    private static partial Regex StorePath();

    // Windows stores these names with each letter moved 13 places.
    private static string Decode(string s) => string.Concat(s.Select(c =>
        c is >= 'A' and <= 'Z' ? (char)((c - 'A' + 13) % 26 + 'A') : c is >= 'a' and <= 'z' ? (char)((c - 'a' + 13) % 26 + 'a') : c));

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath(in Guid id, uint flags, IntPtr token, out IntPtr path);

    // Paths can start with the ID of a Windows folder, such as {6D809377...}\Steam\steam.exe.
    private static string Expand(string path)
    {
        if (!path.StartsWith('{') || path.IndexOf('}') is var end && end < 0 || !Guid.TryParse(path[..(end + 1)], out var id)) return path;
        var ok = SHGetKnownFolderPath(id, 0, IntPtr.Zero, out var p) == 0;
        var folder = ok ? Marshal.PtrToStringUni(p)! : "";
        Marshal.FreeCoTaskMem(p);
        return ok ? folder + path[(end + 1)..] : "";
    }

    // Some apps are recorded by an ID ("Chrome"). The Start menu's app list says which program each ID opens.
    private static Dictionary<string, string> AppIdTargets()
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!)!;
            foreach (dynamic item in shell.NameSpace("shell:AppsFolder").Items())
                if (item.ExtendedProperty("System.Link.TargetParsingPath") is string { Length: > 0 } target)
                    found.TryAdd((string)item.Path, target);
        }
        catch { }
        return found;
    }
}
