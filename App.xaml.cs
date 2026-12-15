using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;

namespace BloatwareScan;

public partial class App : Application
{
    private void OnStartup(object sender, StartupEventArgs e)
    {
        // "--report file.json" saves the scan to a file without opening the window. Used for testing.
        if (e.Args is ["--report", var path])
        {
            var options = new JsonSerializerOptions { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
            File.WriteAllText(path, JsonSerializer.Serialize(Scanner.Run(), options));
            Shutdown();
            return;
        }
        // "--files totals.json" saves only counts and totals from the large-file search, never file names.
        if (e.Args is ["--files", var to, .. var rest])
        {
            var r = LargeFiles.Run(Scanner.Run().Apps, rest.FirstOrDefault(), null, CancellationToken.None);
            File.WriteAllText(to, JsonSerializer.Serialize(new { Folders = r.Folders.Count, FolderBytes = r.Folders.Sum(f => f.Bytes), AppDataFolders = r.Folders.Count(f => f.Kind == "App data"),
                Overlaps = r.Folders.Count(a => r.Folders.Any(b => a != b && a.Path.StartsWith(b.Path + "\\", StringComparison.OrdinalIgnoreCase))), r.FilesOverLimit, Listed = r.Files.Count, r.BytesLookedAt, r.Seconds }));
            Shutdown();
            return;
        }
        // "--whole totals.json" saves how the whole drive adds up. Personal files appear only as totals.
        if (e.Args is ["--whole", var where])
        {
            var scan = Scanner.Run();
            var f = LargeFiles.Run(scan.Apps, null, null, CancellationToken.None);
            var s = SystemSpace.Run(scan.Apps, CancellationToken.None);
            File.WriteAllText(where, JsonSerializer.Serialize(new { Apps = Scanner.Total(scan.Apps), Files = f.BytesLookedAt, BigFolders = f.Folders.Sum(x => x.Bytes), System = s.Bytes, s.RecycleBytes, s.RecycleItems, s.DriveUsed, s.Seconds, s.Parts }));
            Shutdown();
            return;
        }
        // "--activity totals.json seconds" watches memory and processor use for a while, then saves the totals. Used for testing.
        if (e.Args is ["--activity", var target, var length])
        {
            var watch = new ActivityWatcher(Scanner.Run().Apps);
            ActivityResult? a = null;
            for (var until = DateTime.Now.AddSeconds(int.Parse(length)); DateTime.Now < until; Thread.Sleep(2000)) a = watch.Sample();
            File.WriteAllText(target, JsonSerializer.Serialize(new { a!.Seconds, a.CpuNow, a.MemoryUsed, a.MemoryTotal, Apps = a.Apps.Select(u => new { u.Name, u.Key, u.IsWindows, Matched = u.App is not null, u.CpuNow, u.CpuAverage, u.CpuPeak, u.Memory, u.MemoryPeak, u.MemoryAverage, u.Programs, u.HasWindow }) }));
            Shutdown();
            return;
        }
        // "--look-in folder" limits the large-file search to one folder. Used with made-up files for testing and pictures.
        new MainWindow(e.Args is ["--look-in", var only] ? only : null).Show();
    }
}
