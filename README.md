# Reopen

**Ctrl+Shift+T for everything.**

Closed the wrong window? Press **Ctrl+Shift+T** and the last app, File Explorer folder or window you
closed comes back, **exactly where it was**: same screen, same size, maximized if it was. Press it again
for the one before. A small card says what came back.

Free and open source (MIT) · Windows 10 and 11 · by [p4rkr](https://p4rkr.online)

## Get it

1. Download **Reopen-…-win-x64.zip** from the [latest release](../../releases/latest) and unzip it.
2. Run **Reopen.exe**. A card says *Reopen is running in the tray*; that's it.

Nothing to install, no account, no internet needed. It's one file; put it wherever you like (for
example `Documents\Apps\Reopen.exe`) before the first run. Reopen can only remember what closes while
it's running, so it **starts with Windows** from the first run (tray → *Start with Windows* to turn
that off).

> **"Windows protected your PC"?** New downloads that aren't code-signed yet get that screen. Click
> **More info → Run anyway**. Every line of the code is in this repository if you'd like to check first.

## What comes back

- **Folders** open again in File Explorer, on the same folder.
- **Apps** start again with the same command line and working folder. When the window title names a
  file the command line doesn't (Windows 11 Notepad, apps that open files from their own dialog),
  Reopen looks for it in the app's folder and in Windows' Recent items and hands it back.
- **Browsers** (Edge, Chrome, Brave, Opera, Vivaldi and other Chromium browsers) restore the closed
  window themselves, **tabs and all**: Reopen asks the browser to do it rather than starting a blank
  window.
- **Apps that close to the tray** (Steam, Discord…): their window is still there, hidden, so it comes
  back as it was.
- **Where it was:** same screen, size and position, maximized or snapped. If that screen is gone, it
  goes onto the nearest one.

## Plays nice with other shortcuts

Browsers, code editors and terminals use Ctrl+Shift+T themselves (reopen tab, new tab). When one of them
is in front and you've been using it, the key goes to it untouched. When it only came to the front
because you just closed something (or Reopen just brought it back), the key is Reopen's, so pressing it
several times in a row keeps working. Other key choices in the tray (Ctrl+Alt+T, Ctrl+Alt+R,
Ctrl+Alt+F6) work everywhere.

## Leaves alone

Dialogs and popups, tool windows, the desktop, taskbar and Start, splash screens (windows open under
1.5 s), apps running as administrator (unless Reopen is too), and everything that closes while Windows
is logging off, restarting or shutting down.

## Tray menu

**Bring back the last one** · **Recently closed** (pick any of the last 25) · **On** · **Key** ·
**Start with Windows** · **Forget closed list** · **About** · **Quit**

## Privacy

Everything happens on your PC. Reopen never connects to the internet. It keeps three small files in
`%APPDATA%\Reopen`: `settings.json`, `closed.json` (the last 25 closed windows, so the list survives a
restart; it includes their command lines, which can contain file names) and `reopen.log` (app names and
window titles only, never command lines; capped at 1 MB). **Forget closed list** in the tray empties the
list; delete the folder to forget everything.

## Uninstall

Tray → untick **Start with Windows** → **Quit**. Delete `Reopen.exe` and, if you like, the
`%APPDATA%\Reopen` folder.

## For tinkerers

- `settings.json`: `Enabled`, `Key`, `PassThroughApps` (process names that keep Ctrl+Shift+T),
  `KeepCount` (1–100), `PutBackWhereItWas`, `WaitSeconds`, `ShowCard`. Edit it, then run
  `Reopen.exe --reload`.
- `Reopen.exe --quit`, `--reload`, `--reopen`, `--forget` and `--report` talk to the running copy (only
  your own Windows user can). `--report` writes `report.txt` next to the settings: the windows it's
  watching and the closed list, without command lines.

## Building

Needs the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
cd src\Reopen
dotnet build                  # quick debug build
dotnet publish -c Release     # one self-contained Reopen.exe in bin\Release\net10.0-windows\win-x64\publish
```

C# / WinForms. Windows are watched with WinEvent hooks (shown, hidden, destroyed, moved) and placed back
with `SetWindowPlacement`; the key is a low-level keyboard hook on its own thread; the card is a Win32
layered window painted with GDI+. No third-party packages.

Built with help from AI coding tools; designed, tested and released by p4rkr.

## License

[MIT](LICENSE) © 2026 p4rkr
