using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace BloatwareScan;

public sealed record BinItem(string Stored, string Record, string From, long Bytes, DateTime Deleted)
{
    public bool IsFolder => Directory.Exists(Stored);
}

// The Recycle Bin tab. Windows keeps two files for each deleted item: the item itself ($R...) and a small record of
// where it came from ($I...). This reads those records, and can put an item back or delete it for good.
public static class Bin
{
    private static readonly string Me = WindowsIdentity.GetCurrent().User!.Value;

    public static List<BinItem> Read()
    {
        var list = new List<BinItem>();
        foreach (var d in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
        {
            var mine = Path.Combine(d.RootDirectory.FullName, "$Recycle.Bin", Me);
            try
            {
                if (!Directory.Exists(mine)) continue;
                foreach (var record in Directory.EnumerateFiles(mine, "$I*", new EnumerationOptions { AttributesToSkip = 0 }))
                    if (ReadRecord(record) is { } item) list.Add(item);
            }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
        }
        return [.. list.OrderByDescending(i => i.Bytes)];
    }

    private static BinItem? ReadRecord(string record)
    {
        try
        {
            var b = File.ReadAllBytes(record);
            if (b.Length < 28) return null;
            var version = BitConverter.ToInt64(b, 0);
            var from = version == 2 ? Encoding.Unicode.GetString(b, 28, Math.Min(BitConverter.ToInt32(b, 24) * 2, b.Length - 28)) : version == 1 ? Encoding.Unicode.GetString(b, 24, b.Length - 24) : "";
            from = from.Split('\0')[0];
            var stored = Path.Combine(Path.GetDirectoryName(record)!, "$R" + Path.GetFileName(record)[2..]);
            if (from.Length == 0 || !File.Exists(stored) && !Directory.Exists(stored)) return null;
            return new(stored, record, from, BitConverter.ToInt64(b, 8), DateTime.FromFileTime(BitConverter.ToInt64(b, 16)));
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    // Makes sure this is still the same item the person ticked, and that it really is inside their own Recycle Bin.
    private static bool Same(BinItem i)
    {
        var folder = Path.GetDirectoryName(i.Stored) ?? "";
        var root = Path.GetPathRoot(i.Stored) ?? "";
        return root.Length == 3 && folder.Equals(Path.Combine(root, "$Recycle.Bin", Me), StringComparison.OrdinalIgnoreCase)
            && Path.GetFileName(i.Stored).StartsWith("$R", StringComparison.OrdinalIgnoreCase) && Path.GetFileName(i.Stored).Length > 2
            && ReadRecord(i.Record) == i;
    }

    // Returns the items that couldn't be deleted, each with a reason.
    public static Task<List<(BinItem Item, string Why)>> DeleteForGood(List<BinItem> items) => Each(items, i =>
    {
        if (!Deleter.Erase(i.Stored)) return "Windows wouldn't delete all of it. It may be in use.";
        File.Delete(i.Record);
        return null;
    });

    public static Task<List<(BinItem Item, string Why)>> PutBack(List<BinItem> items) => Each(items, i =>
    {
        if (File.Exists(i.From) || Directory.Exists(i.From)) return "Something with the same name is already there.";
        Directory.CreateDirectory(Path.GetDirectoryName(i.From)!);
        if (i.IsFolder) Directory.Move(i.Stored, i.From); else File.Move(i.Stored, i.From, false);
        File.Delete(i.Record);
        return null;
    });

    private static Task<List<(BinItem, string)>> Each(List<BinItem> items, Func<BinItem, string?> act) => Deleter.OnOwnThread(() =>
    {
        var problems = new List<(BinItem, string)>();
        foreach (var i in items)
            try { if ((Same(i) ? act(i) : "It changed since the list was made.") is { } why) problems.Add((i, why)); }
            catch (Exception x) { problems.Add((i, x.Message)); }
        SHUpdateRecycleBinIcon();
        return problems;
    });

    [DllImport("shell32.dll")] private static extern int SHUpdateRecycleBinIcon();
}
