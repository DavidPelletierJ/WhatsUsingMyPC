using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace BloatwareScan;

public readonly record struct Moment(double At, double Cpu, long Memory);

// What one app has used since the recording started. An app's programs are added together.
public sealed class Used(string key, string name, bool isWindows)
{
    public string Key => key;
    public string Name { get; set; } = name;
    public bool IsWindows => isWindows;
    public AppEntry? App { get; set; }
    public double CpuNow, CpuPeak, CpuAverage;
    public long Memory, MemoryPeak;
    public double MemoryAverage;
    public int Programs;
    public bool HasWindow, EverHadWindow;
    public double FirstSeen;
    internal double CpuSeconds, MemorySum;
    internal int Samples;
    public List<Moment> History { get; } = [];
    public Used Copy() => (Used)MemberwiseClone();
}

public sealed record ActivityResult(List<Used> Apps, double Seconds, double CpuNow, long MemoryUsed, long MemoryTotal);

// READ ONLY. Asks Windows how much processor time and memory each running program is using.
// It records only while the window is open, keeps it in memory, and never stops or changes a program.
public sealed class ActivityWatcher(List<AppEntry> apps)
{
    public const double Window = 600; // The charts show the last 10 minutes.
    private sealed record Program(int Id, int Parent, long Created, long CpuTicks, long Memory, string Name);
    private sealed record Last(long Created, long CpuTicks);

    private readonly Dictionary<string, Used> _used = [];
    private readonly Dictionary<int, (long Created, string Key)> _known = [];
    private readonly Dictionary<string, string> _services = Scanner.ServicePrograms();
    private Dictionary<int, Last> _last = [];
    private List<AppEntry> _apps = apps;
    private long _lastStamp, _lastClock;
    private double _seconds;
    private static readonly string WindowsFolder = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + @"\";

    // After a new scan, keep the recording but match programs to the new list of apps.
    public void Use(List<AppEntry> apps) { lock (_used) { _apps = apps; _known.Clear(); } }

    public void StartOver() { lock (_used) { _used.Clear(); _known.Clear(); _last = []; _seconds = 0; _lastStamp = 0; } }

    public ActivityResult Sample()
    {
        lock (_used)
        {
            var programs = ReadPrograms();
            var stamp = Stopwatch.GetTimestamp();
            var clock = DateTime.UtcNow.ToFileTimeUtc();
            var passed = _lastStamp == 0 ? 0 : Stopwatch.GetElapsedTime(_lastStamp, stamp).TotalSeconds;
            if (passed > 15) passed = 0; // The PC was asleep or frozen, so this stretch tells us nothing.
            _seconds += passed;
            var room = passed * Environment.ProcessorCount;

            var withWindow = WindowOwners();
            var byId = programs.ToDictionary(p => p.Id);
            foreach (var u in _used.Values) (u.CpuNow, u.Memory, u.Programs, u.HasWindow) = (0, 0, 0, false);
            double idle = 0;
            foreach (var p in programs)
            {
                var before = _last.TryGetValue(p.Id, out var l) && l.Created == p.Created ? l.CpuTicks : p.Created > _lastClock && _lastClock > 0 ? 0 : p.CpuTicks;
                var cpu = passed > 0 ? Math.Max(0, p.CpuTicks - before) / 1e7 : 0;
                if (p.Id == 0) { idle = cpu; continue; }
                var u = Identify(p, byId);
                u.CpuSeconds += cpu;
                if (room > 0) u.CpuNow += cpu / room * 100;
                u.Memory += p.Memory;
                u.Programs++;
                u.HasWindow |= withWindow.Contains(p.Id);
            }
            foreach (var u in _used.Values)
            {
                u.EverHadWindow |= u.HasWindow;
                u.CpuPeak = Math.Max(u.CpuPeak, u.CpuNow);
                u.CpuAverage = _seconds > 0 ? u.CpuSeconds / (_seconds * Environment.ProcessorCount) * 100 : 0;
                u.MemoryPeak = Math.Max(u.MemoryPeak, u.Memory);
                if (u.Programs > 0) { u.MemorySum += u.Memory; u.Samples++; }
                u.MemoryAverage = u.Samples > 0 ? u.MemorySum / u.Samples : 0;
                if (passed > 0) u.History.Add(new(_seconds, u.CpuNow, u.Memory));
                if (u.History.Count > 0 && u.History[0].At < _seconds - Window - 10) u.History.RemoveAt(0);
            }
            foreach (var gone in _known.Keys.Where(id => !byId.ContainsKey(id)).ToList()) _known.Remove(gone);
            _last = programs.ToDictionary(p => p.Id, p => new Last(p.Created, p.CpuTicks));
            (_lastStamp, _lastClock) = (stamp, clock);

            var memory = new MemoryInfo { Length = (uint)Marshal.SizeOf<MemoryInfo>() };
            GlobalMemoryStatusEx(ref memory);
            var busy = room > 0 ? Math.Clamp(100 - idle / room * 100, 0, 100) : 0;
            return new(_used.Values.Select(u => u.Copy()).ToList(), _seconds, busy, (long)(memory.Total - memory.Free), (long)memory.Total);
        }
    }

    // A safe copy of one app's history for drawing.
    public Moment[] History(string key) { lock (_used) return _used.TryGetValue(key, out var u) ? [.. u.History] : []; }

    // ---- Which app does a program belong to? ----

    private Used Identify(Program p, Dictionary<int, Program> all)
    {
        if (_known.TryGetValue(p.Id, out var k) && k.Created == p.Created && _used.TryGetValue(k.Key, out var found)) return found;
        var u = Work(p, all);
        _known[p.Id] = (p.Created, u.Key);
        return u;
    }

    private Used Work(Program p, Dictionary<int, Program> all)
    {
        if (p.Id == Environment.ProcessId) return Get("self", "This window (What's Using My PC)", false, null);
        // Many apps show web pages through Edge WebView. Count that under the app that opened it.
        if (p.Name.Equals("msedgewebview2.exe", StringComparison.OrdinalIgnoreCase) && all.TryGetValue(p.Parent, out var parent) && parent.Id != p.Id && parent.Created <= p.Created)
            return Identify(parent, all);
        // Windows won't say where some protected services are, so look them up in its list of services.
        var path = PathOf(p.Id) is { Length: > 0 } known ? known : _services.GetValueOrDefault(p.Name, "");
        if (Scanner.Owner(_apps, path) is { } app) return Get($"app:{app.Id}|{app.Name}", app.Name, false, app);
        var isWindows = path.Length > 0 ? path.StartsWith(WindowsFolder, StringComparison.OrdinalIgnoreCase) || path.Contains(@"\Common Files\microsoft shared\ink\", StringComparison.OrdinalIgnoreCase)
            : File.Exists(Path.Combine(Environment.SystemDirectory, "wbem", p.Name)) || !p.Name.Contains('.') && p.Name is "System" or "Registry" or "Memory Compression" or "Secure System" || File.Exists(Path.Combine(Environment.SystemDirectory, p.Name));
        if (isWindows) return Get("windows", "Windows", true, null);
        var name = "";
        try { if (path.Length > 0) name = FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim() ?? ""; } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
        return Get("exe:" + p.Name.ToLowerInvariant(), name.Length > 0 ? name : p.Name, false, null);
    }

    private Used Get(string key, string name, bool isWindows, AppEntry? app)
    {
        if (!_used.TryGetValue(key, out var u)) _used[key] = u = new Used(key, name, isWindows) { FirstSeen = _seconds };
        u.App = app ?? u.App;
        return u;
    }

    private static string PathOf(int id)
    {
        var h = OpenProcess(0x1000, false, id); // Only enough access to ask for its name.
        if (h == IntPtr.Zero) return "";
        try
        {
            var text = new StringBuilder(1024);
            var size = text.Capacity;
            return QueryFullProcessImageNameW(h, 0, text, ref size) ? text.ToString() : "";
        }
        finally { CloseHandle(h); }
    }

    // ---- Asking Windows ----

    // One question to Windows returns every running program at once, so watching costs very little.
    private static List<Program> ReadPrograms()
    {
        var size = 1 << 20;
        while (true)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                var answer = NtQuerySystemInformation(5, buffer, size, out var needed);
                if (answer == unchecked((int)0xC0000004)) { size = Math.Max(size * 2, needed + (1 << 16)); continue; }
                if (answer != 0) throw new InvalidOperationException("Windows didn't return the list of running programs.");
                var list = new List<Program>();
                for (var at = buffer; ;)
                {
                    var letters = Marshal.ReadInt16(at, 56) / 2;
                    var text = Marshal.ReadIntPtr(at, 64);
                    list.Add(new((int)Marshal.ReadInt64(at, 80), (int)Marshal.ReadInt64(at, 88), Marshal.ReadInt64(at, 32),
                        Marshal.ReadInt64(at, 40) + Marshal.ReadInt64(at, 48), Marshal.ReadInt64(at, 8), letters > 0 && text != IntPtr.Zero ? Marshal.PtrToStringUni(text, letters) : ""));
                    var next = Marshal.ReadInt32(at);
                    if (next == 0) return list;
                    at += next;
                }
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }

    private static HashSet<int> WindowOwners()
    {
        var owners = new HashSet<int>();
        EnumWindows((w, _) =>
        {
            if (!IsWindowVisible(w) || GetWindowTextLengthW(w) == 0) return true;
            if (DwmGetWindowAttribute(w, 14, out var hidden, 4) == 0 && hidden != 0) return true;
            GetWindowThreadProcessId(w, out var id);
            owners.Add(id);
            // Store apps sit inside a frame that belongs to Windows, so look for the app's own window inside it.
            var inner = FindWindowExW(w, IntPtr.Zero, "Windows.UI.Core.CoreWindow", null);
            if (inner != IntPtr.Zero) { GetWindowThreadProcessId(inner, out var app); owners.Add(app); }
            return true;
        }, IntPtr.Zero);
        return owners;
    }

    [StructLayout(LayoutKind.Sequential)] private struct MemoryInfo { public uint Length, Load; public ulong Total, Free, PageTotal, PageFree, VirtualTotal, VirtualFree, Extended; }
    private delegate bool EachWindow(IntPtr window, IntPtr extra);
    [DllImport("ntdll.dll")] private static extern int NtQuerySystemInformation(int what, IntPtr buffer, int size, out int needed);
    [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MemoryInfo info);
    [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, int id);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, StringBuilder path, ref int size);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EachWindow each, IntPtr extra);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern int GetWindowTextLengthW(IntPtr window);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int process);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string type, string? title);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr window, int what, out int value, int size);
}
