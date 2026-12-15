using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace BloatwareScan;

public sealed record Contents(long Bytes, long Files, DateTime Changed, bool SomeUnreadable);

// Moves files and folders to the Recycle Bin, after the person confirms. If Windows can't use the Recycle Bin, it stops
// and leaves the item where it is. Deleting for good happens only in the Recycle Bin tab (RecycleBin.cs).
public static class Deleter
{
    // ---- Is this safe to offer? ----

    // Returns a plain reason if this shouldn't be deleted here, or null if it can be.
    public static string? WhyNot(string path, List<AppEntry> apps)
    {
        try
        {
            path = Path.GetFullPath(path);
            if (path == Path.GetPathRoot(path)) return "This is a whole drive.";
            path = path.TrimEnd('\\');
            var isFolder = Directory.Exists(path);
            if (!isFolder && !File.Exists(path)) return "This isn't there anymore. Scan again to update the list.";
            FileSystemInfo info = isFolder ? new DirectoryInfo(path) : new FileInfo(path);
            if (info.LinkTarget is not null) return "This is a link to something stored somewhere else.";
            if (!isFolder && info.Attributes.HasFlag(FileAttributes.System)) return "Windows marks this as a system file.";
            var real = RealPath(path);
            if (real.Length == 0) return "Windows won't say exactly where this is, so it can't be checked.";
            return Check(real, apps) ?? Check(path, apps);
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return "Windows won't let this be checked."; }
    }

    private static string? Check(string path, List<AppEntry> apps)
    {
        var root = Path.GetPathRoot(path) ?? "";
        if (path.StartsWith(@"\\")) return "This is on another computer.";
        var parts = path[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return "This is a whole drive.";
        if (LargeFiles.SkipAtRoot.Contains(parts[0])) return "This belongs to Windows or an installed program.";
        if (parts.Any(p => p.Equals("AppData", StringComparison.OrdinalIgnoreCase))) return "An app keeps its data here. Look for a setting inside that app instead.";
        if (parts.Any(p => p.StartsWith('.'))) return "Folders that start with a dot belong to a program.";

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var users = Path.GetDirectoryName(profile)!;
        if (Same(path, users) || Same(Path.GetDirectoryName(path) ?? "", users)) return "This holds everything in a user account.";
        if (Under(path, users) && !Under(path, profile) && !Under(path, Path.Combine(users, "Public"))) return "This belongs to another user account.";
        if (MainFolders().FirstOrDefault(m => Same(path, m) || Under(m, path)) is not null) return "This is one of your main folders, such as Documents or Downloads. Open it and choose what's inside instead.";

        foreach (var a in apps)
            foreach (var f in new[] { a.Folder, a.DataFolder })
            {
                if (f.Length == 0) continue;
                if (Same(path, f) || Under(f, path)) return $"{a.Name} is installed in here. Uninstall it instead.";
                if (Under(path, f)) return $"This is part of {a.Name}. Uninstall it instead.";
            }
        // The download is a single file that can sit anywhere, such as Downloads, so only that file is protected. A normal build has a folder of its own.
        var folder = AppContext.BaseDirectory.TrimEnd('\\');
        var self = File.Exists(Path.Combine(folder, typeof(Deleter).Assembly.GetName().Name + ".dll")) ? folder : Environment.ProcessPath ?? folder;
        return Same(path, self) || Under(self, path) || Under(path, self) ? "This app is running from here." : null;
    }

    private static bool Same(string a, string b) => a.TrimEnd('\\').Equals(b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    private static bool Under(string inner, string outer) => inner.StartsWith(outer.TrimEnd('\\') + @"\", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> OneDrives() => new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" }.Select(Environment.GetEnvironmentVariable).OfType<string>().Where(p => p.Length > 0);
    public static bool InOneDrive(string path) => OneDrives().Any(o => Under(path, o));

    private static List<string> MainFolders()
    {
        var all = new List<string>(OneDrives());
        foreach (var f in new[] { Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.MyPictures, Environment.SpecialFolder.MyMusic, Environment.SpecialFolder.MyVideos,
            Environment.SpecialFolder.CommonDesktopDirectory, Environment.SpecialFolder.CommonDocuments, Environment.SpecialFolder.CommonPictures, Environment.SpecialFolder.CommonMusic, Environment.SpecialFolder.CommonVideos })
            all.Add(Environment.GetFolderPath(f));
        foreach (var id in new[] { "374DE290-123F-4565-9164-39C4925E467B", "3D644C9B-1FB8-4F30-9B45-F670235F79C0" }) // Downloads, Public Downloads
            if (SHGetKnownFolderPath(new Guid(id), 0, IntPtr.Zero, out var p) == 0) { all.Add(Marshal.PtrToStringUni(p)!); Marshal.FreeCoTaskMem(p); }
        return [.. all.Where(p => p.Length > 0)];
    }

    // Follows links in the folders above, so a shortcut route can't hide where something really is.
    internal static string RealPath(string path)
    {
        var h = CreateFileW(@"\\?\" + path, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        if (h == new IntPtr(-1)) return "";
        try
        {
            var text = new StringBuilder(2048);
            var n = GetFinalPathNameByHandleW(h, text, text.Capacity, 0);
            return n is > 0 and < 2048 ? text.ToString().Replace(@"\\?\UNC\", @"\\").Replace(@"\\?\", "") : "";
        }
        finally { CloseHandle(h); }
    }

    // ---- Will it fit in the Recycle Bin? ----

    // Windows permanently removes the oldest deleted items when the Recycle Bin is full, so this makes sure that can't happen.
    public static string? WhyNotBin(string path, long bytes)
    {
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            using var policy = hive.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer");
            if (policy?.GetValue("NoRecycleFiles") is int and not 0) return "The Recycle Bin is turned off on this PC, so deleting would be permanent.";
        }
        var root = Path.GetPathRoot(RealPath(path)) ?? "";
        if (root.Length == 0) return "The Recycle Bin can't be checked for this drive.";
        var volume = new StringBuilder(64);
        var id = GetVolumeNameForVolumeMountPointW(root, volume, volume.Capacity) ? volume.ToString().Replace(@"\\?\Volume", "").TrimEnd('\\') : "";
        using var bins = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket");
        using var bin = bins?.OpenSubKey(@"Volume\" + id);
        if (bins?.GetValue("NukeOnDelete") is int and not 0 || bin?.GetValue("NukeOnDelete") is int and not 0) return "The Recycle Bin is turned off for this drive, so deleting would be permanent.";
        if (bin?.GetValue("MaxCapacity") is not int megabytes) return "The Recycle Bin's size limit can't be read for this drive, so the app can't be sure this would be kept.";
        if (SystemSpace.BinSize(root) is not { } now) return "Windows won't say how full the Recycle Bin is, so the app can't be sure this would be kept.";
        var (room, used) = ((long)(uint)megabytes << 20, now.Bytes);
        if (bytes > room) return $"This is {Row.Format(bytes)}, and the Recycle Bin on this drive only holds {Row.Format(room)}.";
        if (used + bytes > room) return $"The Recycle Bin holds {Row.Format(room)} and already has {Row.Format(used)} in it. Adding this would make Windows permanently remove your oldest deleted items. Clear some space in the Recycle Bin first.";
        return null;
    }

    // Counts what's there right now, since the scan may be a few minutes old.
    public static Contents Look(string path)
    {
        if (File.Exists(path)) { var f = new FileInfo(path); return new(f.Length, 1, f.LastWriteTime, false); }
        long bytes = 0, files = 0;
        var changed = DateTime.MinValue;
        var unreadable = false;
        var waiting = new Stack<DirectoryInfo>([new DirectoryInfo(path)]);
        while (waiting.TryPop(out var dir))
            try
            {
                foreach (var item in dir.EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = 0 }))
                    if (item is DirectoryInfo d) { if (!d.Attributes.HasFlag(FileAttributes.ReparsePoint) || d.LinkTarget is null) waiting.Push(d); }
                    else if (item is FileInfo f) { bytes += f.Length; files++; if (f.LastWriteTime > changed) changed = f.LastWriteTime; }
            }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException) { unreadable = true; }
        return new(bytes, files, changed, unreadable);
    }

    // ---- Moving it to the Recycle Bin ----

    // Returns null if it's now in the Recycle Bin, or a plain reason if it isn't.
    public static Task<string?> Recycle(string path, List<AppEntry> apps) => OnOwnThread(() =>
    {
        try { return WhyNot(path, apps) ?? WhyNotBin(path, Look(path).Bytes) ?? Move(path); }
        catch (Exception x) { return $"Windows couldn't move this to the Recycle Bin. {x.Message}"; }
    });

    internal static Task<T> OnOwnThread<T>(Func<T> work)
    {
        var done = new TaskCompletionSource<T>();
        var thread = new Thread(() => { try { done.SetResult(work()); } catch (Exception x) { done.SetException(x); } });
        thread.SetApartmentState(ApartmentState.STA); // Windows' own file operations need this.
        thread.IsBackground = false; // Don't let closing the window cut it off halfway.
        thread.Start();
        return done.Task;
    }

    // Deletes for good. Only RecycleBin.cs uses this, and only for items already in this person's Recycle Bin.
    internal static bool Erase(string path)
    {
        SHCreateItemFromParsingName(path, IntPtr.Zero, typeof(IShellItem).GUID, out var item);
        var work = (IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("3ad05575-8857-4850-9277-11b85bdb8e09"))!)!;
        work.SetOperationFlags(0x0614);
        work.DeleteItem(item, new Watcher { ForGood = true });
        work.PerformOperations();
        return !Directory.Exists(path) && !File.Exists(path);
    }

    internal static string? Move(string path)
    {
        SHCreateItemFromParsingName(path, IntPtr.Zero, typeof(IShellItem).GUID, out var item);
        var work = (IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("3ad05575-8857-4850-9277-11b85bdb8e09"))!)!;
        var watch = new Watcher();
        // No Windows pop-ups, use the Recycle Bin, add to Undo, and stop at the first problem.
        work.SetOperationFlags(0x0614 | 0x00080000 | 0x20000000 | 0x00100000);
        work.DeleteItem(item, watch);
        var result = work.PerformOperations();
        var there = Directory.Exists(path) || File.Exists(path);
        if (!there && watch.InBin) return null;
        if (watch.Refused) return "Windows said this can't go in the Recycle Bin, so the app stopped. It's still where it was.";
        var code = watch.Result < 0 ? watch.Result : result;
        var why = (uint)code switch
        {
            0x80070020 or 0x80070021 or 0x80270027 or 0x80270028 => "A program is using it. Close that program and try again.",
            0x80070005 or 0x80270022 or 0x80270021 => "Windows won't allow it without administrator access.",
            _ => $"Windows gave error {(uint)code:X8}."
        };
        return there ? $"This wasn't deleted. {why}" : $"This is no longer where it was, and the app couldn't confirm it's in the Recycle Bin. {why}";
    }

    [ComVisible(true)]
    private sealed class Watcher : IFileOperationProgressSink
    {
        public bool InBin, Refused, ForGood;
        public int Result;
        // Windows asks before each delete. Without this mark it would be permanent, so refuse.
        public int PreDeleteItem(uint flags, IShellItem item) { if (ForGood || (flags & 0x80) != 0) return 0; Refused = true; return unchecked((int)0x80004004); }
        public int PostDeleteItem(uint flags, IShellItem item, int result, IntPtr created) { Result = result; InBin = result >= 0 && created != IntPtr.Zero; return 0; }
        public int StartOperations() => 0;
        public int FinishOperations(int result) => 0;
        public int PreRenameItem(uint flags, IntPtr item, IntPtr name) => 0;
        public int PostRenameItem(uint flags, IntPtr item, IntPtr name, int result, IntPtr created) => 0;
        public int PreMoveItem(uint flags, IntPtr item, IntPtr to, IntPtr name) => 0;
        public int PostMoveItem(uint flags, IntPtr item, IntPtr to, IntPtr name, int result, IntPtr created) => 0;
        public int PreCopyItem(uint flags, IntPtr item, IntPtr to, IntPtr name) => 0;
        public int PostCopyItem(uint flags, IntPtr item, IntPtr to, IntPtr name, int result, IntPtr created) => 0;
        public int PreNewItem(uint flags, IntPtr to, IntPtr name) => 0;
        public int PostNewItem(uint flags, IntPtr to, IntPtr name, IntPtr template, uint attributes, int result, IntPtr created) => 0;
        public int UpdateProgress(uint total, uint soFar) => 0;
        public int ResetTimer() => 0;
        public int PauseTimer() => 0;
        public int ResumeTimer() => 0;
    }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] private interface IShellItem;

    // Windows' own file operations, the same ones File Explorer uses. The order of these lines has to match Windows exactly.
    [ComImport, Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        uint Advise(IFileOperationProgressSink sink);
        void Unadvise(uint cookie);
        void SetOperationFlags(uint flags);
        void SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string message);
        void SetProgressDialog(IntPtr dialog);
        void SetProperties(IntPtr properties);
        void SetOwnerWindow(IntPtr owner);
        void ApplyPropertiesToItem(IntPtr item);
        void ApplyPropertiesToItems(IntPtr items);
        void RenameItem(IntPtr item, IntPtr name, IntPtr sink);
        void RenameItems(IntPtr items, IntPtr name);
        void MoveItem(IntPtr item, IntPtr to, IntPtr name, IntPtr sink);
        void MoveItems(IntPtr items, IntPtr to);
        void CopyItem(IntPtr item, IntPtr to, IntPtr name, IntPtr sink);
        void CopyItems(IntPtr items, IntPtr to);
        void DeleteItem(IShellItem item, IFileOperationProgressSink sink);
        void DeleteItems(IntPtr items);
        void NewItem(IntPtr to, uint attributes, IntPtr name, IntPtr template, IntPtr sink);
        [PreserveSig] int PerformOperations();
        [return: MarshalAs(UnmanagedType.Bool)] bool GetAnyOperationsAborted();
    }

    [ComImport, Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperationProgressSink
    {
        [PreserveSig] int StartOperations();
        [PreserveSig] int FinishOperations(int result);
        [PreserveSig] int PreRenameItem(uint flags, IntPtr item, IntPtr name);
        [PreserveSig] int PostRenameItem(uint flags, IntPtr item, IntPtr name, int result, IntPtr created);
        [PreserveSig] int PreMoveItem(uint flags, IntPtr item, IntPtr to, IntPtr name);
        [PreserveSig] int PostMoveItem(uint flags, IntPtr item, IntPtr to, IntPtr name, int result, IntPtr created);
        [PreserveSig] int PreCopyItem(uint flags, IntPtr item, IntPtr to, IntPtr name);
        [PreserveSig] int PostCopyItem(uint flags, IntPtr item, IntPtr to, IntPtr name, int result, IntPtr created);
        [PreserveSig] int PreDeleteItem(uint flags, IShellItem item);
        [PreserveSig] int PostDeleteItem(uint flags, IShellItem item, int result, IntPtr created);
        [PreserveSig] int PreNewItem(uint flags, IntPtr to, IntPtr name);
        [PreserveSig] int PostNewItem(uint flags, IntPtr to, IntPtr name, IntPtr template, uint attributes, int result, IntPtr created);
        [PreserveSig] int UpdateProgress(uint total, uint soFar);
        [PreserveSig] int ResetTimer();
        [PreserveSig] int PauseTimer();
        [PreserveSig] int ResumeTimer();
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)] private static extern void SHCreateItemFromParsingName(string path, IntPtr context, in Guid type, out IShellItem item);
    [DllImport("shell32.dll")] private static extern int SHGetKnownFolderPath(in Guid id, uint flags, IntPtr token, out IntPtr path);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateFileW(string path, uint access, uint share, IntPtr security, uint open, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern int GetFinalPathNameByHandleW(IntPtr file, StringBuilder path, int size, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool GetVolumeNameForVolumeMountPointW(string root, StringBuilder name, int size);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
}
