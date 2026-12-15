using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace BloatwareScan;

public enum UninstallWay { OwnUninstaller, Steam, Store, Epic, WindowsList }

// How one app would be uninstalled. Note says why it has to go through the Windows list, if it does.
public sealed record UninstallPlan(UninstallWay Way, string Program = "", string Options = "", string Note = "");

// Starts an app's own uninstaller, the same one Windows uses. It never deletes an app's files or settings itself,
// and it never uses a quiet option, so the uninstaller can still show its own questions.
public static class Uninstaller
{
    private static readonly string WinDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    private static readonly Regex Guid = new(@"\{[0-9A-F]{8}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{12}\}", RegexOptions.IgnoreCase);

    // Reads Windows' entry fresh each time, so it never acts on an old scan.
    public static UninstallPlan Plan(AppEntry app)
    {
        static UninstallPlan List(string note) => new(UninstallWay.WindowsList, Note: note);
        if (StartupApps.WhyNoChanges() is not null) return List("This window was opened from inside another app, so it can't start an uninstaller safely.");
        if (app.IsEpic) return new(UninstallWay.Epic);
        if (app.IsStore) return app.Families.Count == 1 && Regex.IsMatch(app.Families[0], @"^[A-Za-z0-9.\-]+_[a-z0-9]{13}$") ? new(UninstallWay.Store, app.Families[0]) : List("Windows doesn't list this app the usual way.");
        if (app.Entry is not { } entry) return List("This app doesn't say how to uninstall it.");

        using var k = Open(entry);
        if (k is null || (k.GetValue("DisplayName") as string)?.Trim() != app.Name) return List("It changed since the scan, so scan again first.");
        if (k.GetValue("NoRemove") is 1) return List("This app is marked as one that can't be uninstalled on its own.");
        var command = Environment.ExpandEnvironmentVariables(k.GetValue("UninstallString") as string ?? "").Trim();
        // steam://uninstall opens Steam's own question about that one game.
        if (app.SteamId.Length > 0 && app.SteamId.All(char.IsAsciiDigit)) return new(UninstallWay.Steam, $"steam://uninstall/{app.SteamId}");
        if (Regex.IsMatch(command, @"^""?([a-z]:\\[^""]*\\)?msiexec(\.exe)?""?\s", RegexOptions.IgnoreCase))
            // Some entries open a repair menu instead, so ask Windows Installer to uninstall.
            return Guid.Match(command) is { Success: true } code ? new(UninstallWay.OwnUninstaller, Path.Combine(Environment.SystemDirectory, "msiexec.exe"), "/x " + code.Value) : List("This app's uninstaller isn't set up the usual way.");

        var (program, options) = Split(command);
        if (program.Length == 0) return List("This app's uninstaller is missing.");
        if (StartupApps.Host.IsMatch(Path.GetFileName(program))) return List("This app uninstalls through a Windows tool, so it's safer to do it from Windows.");
        return new(UninstallWay.OwnUninstaller, program, options);
    }

    // Splits "program + options". Without quotes a space could belong to either, so it only accepts a program that's really there.
    internal static (string Program, string Options) Split(string command)
    {
        static bool Good(string p) => Path.IsPathFullyQualified(p) && !p.StartsWith(@"\\") && p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(p);
        if (command.StartsWith('"'))
        {
            var end = command.IndexOf('"', 1);
            return end > 1 && Good(command[1..end]) ? (command[1..end], command[(end + 1)..].Trim()) : ("", "");
        }
        foreach (Match m in Regex.Matches(command, @"\.exe(?=\s|$)", RegexOptions.IgnoreCase))
            if (Good(command[..(m.Index + 4)])) return (command[..(m.Index + 4)], command[(m.Index + 4)..].Trim());
        return ("", "");
    }

    // Starts it and returns null, or returns a plain reason if it didn't start.
    public static string? Start(UninstallPlan plan)
    {
        if (StartupApps.WhyNoChanges() is { } no) return no;
        try
        {
            var start = new ProcessStartInfo(plan.Program, plan.Options) { UseShellExecute = true }; // Lets Windows ask for an administrator if it's needed.
            if (plan.Way == UninstallWay.OwnUninstaller) start.WorkingDirectory = Path.GetDirectoryName(plan.Program)!;
            Process.Start(start)?.Dispose();
            return null;
        }
        catch (Win32Exception x) when (x.NativeErrorCode == 1223) { return "Windows asked for permission and the answer was no."; }
        catch (Exception x) when (x is Win32Exception or FileNotFoundException or InvalidOperationException) { return $"Its uninstaller wouldn't start. {x.Message}"; }
    }

    // Windows removes Store apps itself. Returns null once it's really gone, or a plain reason.
    public static async Task<string?> RemoveStore(string family)
    {
        if (StartupApps.WhyNoChanges() is { } no) return no;
        var script = $"$ErrorActionPreference='Stop'; $ProgressPreference='SilentlyContinue'; $p=@(Get-AppxPackage | Where-Object PackageFamilyName -eq '{family}'); if(-not $p){{exit 3}}; if($p | Where-Object {{$_.NonRemovable -or $_.SignatureKind -eq 'System'}}){{exit 4}}; "
            + $"$p | Remove-AppxPackage; if(Get-AppxPackage | Where-Object PackageFamilyName -eq '{family}'){{exit 5}}";
        try
        {
            var start = new ProcessStartInfo(Path.Combine(WinDir, @"System32\WindowsPowerShell\v1.0\powershell.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-Command", script }) start.ArgumentList.Add(a);
            start.Environment.Remove("PSModulePath"); // A newer PowerShell's setting can stop this one finding its own tools.
            using var run = Process.Start(start)!;
            var error = run.StandardError.ReadToEndAsync();
            await run.WaitForExitAsync();
            await error;
            return run.ExitCode switch { 0 => null, 3 => "It isn't installed anymore.", 4 => "Windows doesn't allow this one to be removed.", _ => "Windows couldn't remove it. Try it from Windows Settings to see why." };
        }
        catch (Exception x) when (x is Win32Exception or InvalidOperationException) { return $"Windows couldn't start the removal. {x.Message}"; }
    }

    // An uninstaller often closes and carries on as another program, so the sure sign it finished is Windows dropping the app from its list.
    public static bool StillListed(UninstallEntry entry) { using var k = Open(entry); return k?.GetValue("DisplayName") is string; }

    private static RegistryKey? Open(UninstallEntry e)
    {
        using var b = RegistryKey.OpenBaseKey(e.Hive, e.View);
        return b.OpenSubKey(Scanner.Uninstall + @"\" + e.Key);
    }

    public static bool HasEpicLauncher { get { using var k = Registry.ClassesRoot.OpenSubKey(@"com.epicgames.launcher\shell\open\command"); return k is not null; } }
}
