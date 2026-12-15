using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace BloatwareScan;

// The uninstall button. It always asks first, then watches Windows' list so it only says an app is gone when it really is.
public partial class MainWindow
{
    private readonly List<(string Name, UninstallEntry Entry, DateTime Until)> _leaving = [];
    private DispatcherTimer? _leavingClock;

    private static string UninstallLabel(UninstallPlan plan) => plan.Way switch { UninstallWay.Epic => "Open Epic Games Launcher", UninstallWay.WindowsList => "Open Windows uninstall", _ => "Uninstall" };

    private static bool CanUninstall(AppEntry a) => a.Verdict != Verdict.LeaveAlone && (!a.IsEpic || Uninstaller.HasEpicLauncher);

    private void SetUninstall(Button button, AppEntry a)
    {
        button.Visibility = CanUninstall(a) ? Visibility.Visible : Visibility.Collapsed;
        button.Content = UninstallLabel(Uninstaller.Plan(a));
        button.IsEnabled = !_busy;
    }

    private AppEntry? AppFor(BigItem item) => _scan?.Apps.FirstOrDefault(a => a.CameWithWindows && a.Name == item.Title && a.Folder == item.Path);

    private void OnUninstall(object sender, RoutedEventArgs e) { if (List.SelectedItem is Row r) AskUninstall(r.App); }

    private async void AskUninstall(AppEntry a)
    {
        if (_busy || !Again.IsEnabled || !CanUninstall(a)) return;
        if (a.Entry is { } listed && !Uninstaller.StillListed(listed))
        {
            Say($"{a.Name} isn't installed anymore, so the list is updating.");
            Scan();
            return;
        }
        var plan = Uninstaller.Plan(a);
        var size = a.SizeKind == SizeKind.Unknown ? "Size unknown" : Row.Format(a.SizeBytes);
        if (plan.Way == UninstallWay.WindowsList)
        {
            if (AskWindow.Ask(this, $"Uninstall {a.Name} from Windows?", $"{plan.Note} This opens Windows' list of installed apps instead. Find {a.Name} there and choose Uninstall.", [(a.Name, size)], "Open Windows uninstall")) LargeFiles.OpenSettings("appsfeatures");
            return;
        }
        if (plan.Way == UninstallWay.Epic)
        {
            if (AskWindow.Ask(this, $"Uninstall {a.Name} from Epic?", $"Epic removes its own games. This opens the launcher. Find {a.Name} in your library and uninstall it there, then scan again.", [(a.Name, size)], "Open Epic Games Launcher")
                && Uninstaller.Start(plan with { Program = "com.epicgames.launcher://" }) is { } closed) Say($"The Epic Games Launcher didn't open. {closed}");
            return;
        }

        var how = plan.Way switch
        {
            UninstallWay.Steam => "This opens Steam, which shows its own question about this game.",
            UninstallWay.Store => "Windows removes it as soon as you choose Uninstall, and closes it if it's open.",
            _ => "This starts the app's own uninstaller, the same one Windows uses. It may ask for administrator permission. Some uninstallers start right away without asking again."
        };
        var advice = a.Verdict == Verdict.YourCall && a.Category != Category.Games && !a.Why.StartsWith("Not on either list") ? $"\n\n{a.Why}" : "";
        var warning = (a.CameWithWindows ? "This app came with Windows. It's one Windows can do without, and you can usually get it back from the Microsoft Store.\n\n" : "")
            + "This can't be undone. Apps don't go to the Recycle Bin, and uninstalling can also delete settings or game saves.";
        if (!AskWindow.Ask(this, $"Uninstall {a.Name}?", how + advice, [(a.Name, size)], "Uninstall", warning)) return;

        // Time may have passed while the question was open, so check that it would still do the same thing.
        if (Uninstaller.Plan(a) != plan) { Say($"{a.Name} wasn't uninstalled. It changed while the question was open, so scan again first."); return; }
        if (plan.Way == UninstallWay.Store)
        {
            Busy(true);
            Say($"Removing {a.Name}.");
            var failed = await Uninstaller.RemoveStore(plan.Program);
            Busy(false);
            Say(failed is null ? $"{a.Name} is uninstalled." : $"{a.Name} wasn't removed. {failed}");
            if (failed is null) Scan();
            return;
        }
        if (Uninstaller.Start(plan) is { } problem) { Say($"{a.Name} wasn't uninstalled. {problem}"); return; }
        Say($"{(plan.Way == UninstallWay.Steam ? "Steam has" : "Its uninstaller has")} taken over for {a.Name}. This list updates by itself once it's gone. If you cancel there, it stays on the list.");
        _leaving.RemoveAll(l => l.Entry == a.Entry);
        _leaving.Add((a.Name, a.Entry!, DateTime.Now.AddMinutes(30)));
        if (_leavingClock is null)
        {
            _leavingClock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _leavingClock.Tick += (_, _) => CheckLeaving();
        }
        _leavingClock.Start();
    }

    private void CheckLeaving()
    {
        // Never refresh underneath an open question or another job.
        if (_closed || _busy || !Again.IsEnabled || OwnedWindows.Count > 0) return;
        var gone = _leaving.Where(l => !Uninstaller.StillListed(l.Entry)).ToList();
        _leaving.RemoveAll(l => gone.Contains(l) || DateTime.Now > l.Until);
        if (_leaving.Count == 0) _leavingClock!.Stop();
        if (gone.Count == 0) return;
        Say($"{string.Join(" and ", gone.Select(g => g.Name))} {(gone.Count == 1 ? "is" : "are")} uninstalled.");
        Scan();
    }

    private void Say(string text) => (Notice.Text, Notice.Visibility) = (text, Visibility.Visible);
}
