# What's Using My PC

A Windows app that shows what is using your storage, memory and startup, and lets you decide what to do about it.

![The Overview tab, with a summary of what changed since the first scan](docs/overview.png)

*The pictures were taken in Windows Sandbox with made-up apps and files.*

## What it shows

- **Overview:** what is taking up your storage, and what has changed since your first scan.
- **Activity:** the memory and processor use of each running app, updated every two seconds while the window is open.
- **Startup:** the apps that open when you sign in.
- **Unused apps:** apps last opened more than 90 days ago. If there is no record of when an app was opened, it says so instead of calling it unused.
- **Games, Large files, Recycle Bin, Bloatware and All apps.**

## What it can do

- Turn startup apps off, and undo one change or all of them.
- Start an app's own uninstaller.
- Move files and folders to the Recycle Bin, put them back, or delete them for good.

## How it stays safe

- It asks before every change, and nothing is selected for you.
- Windows files always come with a warning. Files and apps that Windows needs can't be removed here.
- It only says an app is uninstalled once Windows no longer lists it.
- It never runs as administrator. An uninstaller may ask for permission itself.
- It has no internet features. Its records stay on your PC, in `%LocalAppData%\WhatsUsingMyPC`. They cover apps and totals, not your personal files.

Uninstalling an app and deleting files for good can't be undone.

## Download

[Download WhatsUsingMyPC.exe](https://github.com/DavidPelletierJ/WhatsUsingMyPC/releases/latest/download/WhatsUsingMyPC.exe) for 64-bit Windows. It's one file with nothing to install.

The file isn't signed, so Windows may say it protected your PC from an unknown publisher. To open it anyway, choose **More info**, then **Run anyway**. If you'd rather not, you can build it yourself from the code below.

## Build and run

You need Windows and the [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0).

```powershell
dotnet run -c Release
```

## Limits

- It has been tested on one Windows 11 PC and in Windows Sandbox.
- Scheduled tasks aren't checked.
- Games from the Epic Games Launcher have to be uninstalled in the launcher.

## How it was made

This was my idea, and I directed what it does and how it should behave. It was built with Claude AI and is written in C# with WPF.

## License

MIT. See [LICENSE](LICENSE).
