using System.Diagnostics;
using System.IO;

namespace BloatwareScan;

// READ ONLY. Looks at names, sizes and dates. It never opens a file or reads what's inside one.

public sealed record BigItem(string Path, bool IsFolder, long Bytes, DateTime Changed, string Kind, string Advice, string Title = "", string Action = "");

public sealed record FilesResult(List<BigItem> Folders, List<BigItem> Files, int FilesOverLimit, long BytesLookedAt, double Seconds);

public static class LargeFiles
{
    public const long FolderLimit = 1L << 30;   // 1 GB
    public const long FileLimit = 100L << 20;   // 100 MB
    private const int MostFiles = 200;

    private sealed class Node(string path)
    {
        public string Path => path;
        public long Bytes;
        public DateTime Changed;
        public List<Node> Big { get; } = []; // Only subfolders over the limit are kept.
    }

    // Parts of every drive that belong to Windows or to installed programs.
    internal static readonly HashSet<string> SkipAtRoot = new(StringComparer.OrdinalIgnoreCase)
        { "Windows", "Windows.old", "Program Files", "Program Files (x86)", "ProgramData", "$Recycle.Bin", "System Volume Information", "Recovery", "PerfLogs", "$WinREAgent", "$SysReset", "$Windows.~BT", "$Windows.~WS", "WindowsApps", "Config.Msi", "MSOCache" };

    public static FilesResult Run(IEnumerable<AppEntry> apps, string? onlyIn, IProgress<string>? progress, CancellationToken stop)
    {
        var clock = Stopwatch.StartNew();
        // Anything an app already counts is left out, so nothing is counted twice.
        var counted = apps.SelectMany(a => new[] { a.Folder, a.DataFolder }).Where(f => f.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var files = new List<BigItem>();
        var roots = onlyIn is not null ? [onlyIn] : DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady).Select(d => d.RootDirectory.FullName).ToArray();
        var folders = new List<BigItem>();
        long looked = 0;
        foreach (var root in roots)
        {
            progress?.Report($"Looking for large files on {root.TrimEnd('\\')}");
            var top = Walk(new DirectoryInfo(root), 0, onlyIn is null, counted, files, stop);
            looked += top.Bytes;
            Pick(top, true, folders);
        }
        return new([.. folders.OrderByDescending(f => f.Bytes)], [.. files.OrderByDescending(f => f.Bytes).Take(MostFiles)], files.Count, looked, clock.Elapsed.TotalSeconds);
    }

    private static Node Walk(DirectoryInfo dir, int depth, bool isDrive, HashSet<string> counted, List<BigItem> files, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var node = new Node(dir.FullName);
        var inside = new List<DirectoryInfo>();
        try
        {
            foreach (var item in dir.EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 }))
            {
                if (item is DirectoryInfo d)
                {
                    if (depth == 0 && isDrive && SkipAtRoot.Contains(d.Name) || counted.Contains(d.FullName)) continue;
                    if (d.Attributes.HasFlag(FileAttributes.ReparsePoint) && IsLink(d)) continue; // A link points somewhere else.
                    inside.Add(d);
                }
                else if (item is FileInfo f)
                {
                    var flags = (int)f.Attributes;
                    const int onlineOnly = 0x400000 | 0x40000 | 0x1000; // Kept in OneDrive or similar, so it takes no space here.
                    if ((flags & onlineOnly) != 0 || depth == 0 && isDrive && f.Attributes.HasFlag(FileAttributes.System)) continue;
                    if (f.Attributes.HasFlag(FileAttributes.ReparsePoint) && IsLink(f)) continue;
                    node.Bytes += f.Length;
                    if (f.LastWriteTime > node.Changed) node.Changed = f.LastWriteTime;
                    if (f.Length >= FileLimit) lock (files) files.Add(new(f.FullName, false, f.Length, f.LastWriteTime, Kind(f), Advice(f.FullName)));
                }
            }
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { /* Windows won't show us the rest of this folder. */ }

        void One(DirectoryInfo d)
        {
            var child = Walk(d, depth + 1, isDrive, counted, files, stop);
            lock (node)
            {
                node.Bytes += child.Bytes;
                if (child.Changed > node.Changed) node.Changed = child.Changed;
                if (child.Bytes >= FolderLimit) node.Big.Add(child);
            }
        }
        if (depth < 4) Parallel.ForEach(inside, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = stop }, One);
        else inside.ForEach(One);
        return node;
    }

    private static bool IsLink(FileSystemInfo i) { try { return i.LinkTarget is not null; } catch { return true; } }

    // Picks folders that never overlap. If one subfolder holds most of the space, it names that one instead of its parent.
    private static void Pick(Node n, bool isRoot, List<BigItem> picked)
    {
        if (isRoot || IsContainer(n.Path)) { foreach (var b in n.Big) Pick(b, false, picked); return; }
        if (n.Big.FirstOrDefault(b => b.Bytes >= n.Bytes * 0.8) is { } most) { Pick(most, false, picked); return; }
        picked.Add(new(n.Path, true, n.Bytes, n.Changed, IsAppData(n.Path) ? "App data" : "Folder", Advice(n.Path)));
    }

    private static readonly string Profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private static readonly HashSet<string> Containers = new(StringComparer.OrdinalIgnoreCase)
    {
        Path.GetDirectoryName(Profile)!, Profile, Path.Combine(Profile, "AppData"), Path.Combine(Profile, @"AppData\Local"),
        Path.Combine(Profile, @"AppData\Roaming"), Path.Combine(Profile, @"AppData\LocalLow"), Path.Combine(Profile, @"AppData\Local\Packages")
    };
    private static bool IsContainer(string path) => Containers.Contains(path);
    private static bool IsAppData(string path) => path.Contains(@"\AppData\", StringComparison.OrdinalIgnoreCase);

    private static string Advice(string path) => IsAppData(path)
        ? "An app keeps its data here. If you want the space back, look for a setting inside that app instead of deleting this by hand."
        : "This isn't part of Windows or an app the scan lists. Open it and check what's inside before you decide anything.";

    private static string Kind(FileInfo f) => IsAppData(f.FullName) ? "App data" : f.Extension.ToLowerInvariant() switch
    {
        ".mp4" or ".mov" or ".mkv" or ".avi" or ".webm" or ".wmv" or ".m4v" => "Video",
        ".zip" or ".7z" or ".rar" or ".tar" or ".gz" or ".zst" => "Compressed file",
        ".exe" or ".msi" or ".msix" or ".msixbundle" or ".appx" => "Installer or program",
        ".iso" or ".img" or ".vhd" or ".vhdx" or ".vmdk" or ".vdi" => "Disk image",
        ".jpg" or ".jpeg" or ".png" or ".psd" or ".tif" or ".tiff" or ".raw" or ".cr2" or ".nef" => "Image",
        ".wav" or ".mp3" or ".flac" or ".aiff" => "Audio",
        ".pdf" or ".docx" or ".pptx" or ".xlsx" => "Document",
        ".bak" or ".old" => "Backup",
        _ => "Other file"
    };

    // Opens a page of Windows Settings. The person does the rest there.
    public static void OpenSettings(string page) => Process.Start(new ProcessStartInfo("ms-settings:" + page) { UseShellExecute = true })?.Dispose();

    // Opens File Explorer with the item selected, or opens the Recycle Bin. It doesn't change anything.
    public static void ShowInExplorer(string path) => Process.Start(new ProcessStartInfo("explorer.exe", path == SystemSpace.RecycleBin ? path : $"/select,\"{path}\""))?.Dispose();
}
