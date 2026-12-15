using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace BloatwareScan;

public sealed record SystemResult(List<BigItem> Parts, long Bytes, long RecycleBytes, long RecycleItems, long DriveUsed, double Seconds);

// READ ONLY. Accounts for the space that isn't an app or your own files: Windows, its system files,
// shared program folders and the Recycle Bin. It asks for names, sizes and dates, never what's inside a file.
public static class SystemSpace
{
    public const string RecycleBin = "shell:RecycleBinFolder";
    private const long WorthListing = 500L << 20; // 500 MB

    private sealed class Sum { public long Bytes; public long Changed; }

    public static SystemResult Run(List<AppEntry> apps, CancellationToken stop)
    {
        var clock = Stopwatch.StartNew();
        var counted = apps.SelectMany(a => new[] { a.Folder, a.DataFolder }).Where(f => f.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var seen = new ConcurrentDictionary<(uint, ulong), bool>();
        var parts = new List<BigItem>();
        var drives = DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady).ToList();

        var bin = BinSize(null) ?? (Bytes: 0, Items: 0);
        if (bin.Bytes > 0) parts.Add(BinItem(bin.Bytes));

        foreach (var root in drives.Select(d => d.RootDirectory.FullName))
        {
            AddFile(root + "hiberfil.sys", "Hibernation file", "Windows saves your open work here when it hibernates, and uses it for Fast startup. Don't delete it by hand. It goes away if hibernation is turned off, which also turns off Fast startup.");
            AddFile(root + "pagefile.sys", "Page file", "Windows uses this as extra memory. Leave it alone.");
            AddFile(root + "swapfile.sys", "Swap file", "Windows uses this as extra memory for Store apps. Leave it alone.");
            AddFolder(root + "Windows", "Windows", "Windows itself. Don't delete anything in here by hand. Storage in Windows Settings can safely clear old update files.");
            AddFolder(root + "Windows.old", "Previous version of Windows", "Kept so you can go back after an upgrade. Storage in Windows Settings can remove it safely.");
            foreach (var shared in new[] { "Program Files", "Program Files (x86)", "ProgramData" })
            {
                if (!Directory.Exists(root + shared)) continue;
                var rest = new Sum();
                foreach (var item in Items(new DirectoryInfo(root + shared)))
                {
                    if (item is DirectoryInfo d)
                    {
                        if (counted.Contains(d.FullName) || d.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                        var sum = Measure(d);
                        if (sum.Bytes >= WorthListing) { var (kind, advice) = Explain(d.Name); parts.Add(new(d.FullName, true, sum.Bytes, new DateTime(sum.Changed), kind, advice)); }
                        else Join(rest, sum);
                    }
                    else if (item is FileInfo f) Count(f, rest);
                }
                if (rest.Bytes > 0) parts.Add(new(root + shared, true, rest.Bytes, new DateTime(rest.Changed), "Shared",
                    "Many small folders added together, each under 500 MB, that aren't counted under an app.", $"Smaller folders in {shared}"));
            }
        }
        return new([.. parts.OrderByDescending(p => p.Bytes)], parts.Sum(p => p.Bytes) - bin.Bytes, bin.Bytes, bin.Items, drives.Sum(d => d.TotalSize - d.TotalFreeSpace), clock.Elapsed.TotalSeconds);

        void AddFile(string path, string title, string advice)
        {
            try { if (new FileInfo(path) is { Exists: true, Length: > 0 } f) parts.Add(new(path, false, f.Length, f.LastWriteTime, "Windows", advice, title)); }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
        }

        void AddFolder(string path, string title, string advice)
        {
            if (!Directory.Exists(path)) return;
            var sum = Measure(new DirectoryInfo(path));
            if (sum.Bytes > 0) parts.Add(new(path, true, sum.Bytes, new DateTime(sum.Changed), "Windows", advice, title));
        }

        (string, string) Explain(string folder)
        {
            if (new[] { "Microsoft", "Windows", "dotnet", "Package Cache", "Common Files", "Packages", "Reference Assemblies" }.Any(s => folder.StartsWith(s, StringComparison.OrdinalIgnoreCase)))
                return ("Shared", "Used by Windows or shared by several programs. Leave it alone.");
            if (apps.FirstOrDefault(a => a.Folder.Split('\\').Contains(folder, StringComparer.OrdinalIgnoreCase)) is { } home)
                return ("App data", $"{home.Name} is installed in a folder with the same name, so this looks like part of it. Leave it to that program.");
            var word = folder.Split(' ', '.', '-', '_')[0];
            var owner = word.Length < 4 ? null : apps.FirstOrDefault(a => a.Publisher.StartsWith(word, StringComparison.OrdinalIgnoreCase)) ?? apps.FirstOrDefault(a => a.Name.Contains(word, StringComparison.OrdinalIgnoreCase));
            return owner is not null
                ? ("App data", $"The name matches {(owner.Publisher.StartsWith(word, StringComparison.OrdinalIgnoreCase) ? owner.Publisher : owner.Name)}, which you still have installed. Leave it to that program.")
                : ("No match found", "The scan couldn't match this to an app you have. It may be left over from one you removed, or belong to one that uses a different name. Look it up before you decide anything.");
        }

        Sum Measure(DirectoryInfo dir, int depth = 0)
        {
            stop.ThrowIfCancellationRequested();
            var sum = new Sum();
            var inside = new List<DirectoryInfo>();
            foreach (var item in Items(dir))
            {
                if (item is DirectoryInfo d) { if (!counted.Contains(d.FullName) && !d.Attributes.HasFlag(FileAttributes.ReparsePoint)) inside.Add(d); }
                else if (item is FileInfo f) Count(f, sum);
            }
            if (depth < 3) Parallel.ForEach(inside, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = stop }, d => { var s = Measure(d, depth + 1); lock (sum) Join(sum, s); });
            else foreach (var d in inside) Join(sum, Measure(d, depth + 1));
            return sum;
        }

        // Windows stores one copy of many files and shows it in two places. Each copy is counted once.
        void Count(FileInfo f, Sum sum)
        {
            try
            {
                var length = f.Length;
                var handle = CreateFileW(@"\\?\" + f.FullName, 0, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero); // 0 = only ask about the file, not open its contents.
                if (handle != new IntPtr(-1))
                {
                    var ok = GetFileInformationByHandle(handle, out var i);
                    CloseHandle(handle);
                    if (ok && i.Links > 1 && !seen.TryAdd((i.Volume, ((ulong)i.IndexHigh << 32) | i.IndexLow), true)) return;
                }
                sum.Bytes += length;
                sum.Changed = Math.Max(sum.Changed, f.LastWriteTime.Ticks);
            }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
        }
    }

    // How much is in the Recycle Bin, on one drive or on all of them.
    public static (long Bytes, long Items)? BinSize(string? root)
    {
        var bin = new BinInfo { Size = Marshal.SizeOf<BinInfo>() };
        return SHQueryRecycleBinW(root, ref bin) == 0 ? (bin.Bytes, bin.Items) : null;
    }

    public static BigItem BinItem(long bytes) => new(RecycleBin, true, bytes, default, "Deleted items",
        "Things you've already deleted. They keep using storage until the Recycle Bin is emptied, and emptying it is permanent, so look through it first.", "Recycle Bin");

    private static void Join(Sum to, Sum from) { to.Bytes += from.Bytes; to.Changed = Math.Max(to.Changed, from.Changed); }

    private static List<FileSystemInfo> Items(DirectoryInfo dir)
    {
        try { return [.. dir.EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 })]; }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { return []; }
    }

    [StructLayout(LayoutKind.Sequential)] private struct BinInfo { public int Size; public long Bytes; public long Items; }
    [StructLayout(LayoutKind.Sequential, Pack = 4)] private struct FileFacts { public uint Attributes; public long Created, Read, Written; public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow; }
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHQueryRecycleBinW(string? root, ref BinInfo info);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateFileW(string path, uint access, uint share, IntPtr security, uint open, uint flags, IntPtr template);
    [DllImport("kernel32.dll")] private static extern bool GetFileInformationByHandle(IntPtr file, out FileFacts facts);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
}
