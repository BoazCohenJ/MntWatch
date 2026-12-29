<p align="center"><img src="assets/icon-512.png" width="96" alt="MntWatch icon"></p>

<h1 align="center">MntWatch</h1>

<p align="center"><b>Hot reload for WSL 2 projects on /mnt/c. MntWatch makes Linux file watchers (Vite, webpack, nodemon, Python reloaders, <code>fs.watch</code>, inotify) see the files you edit in Windows, without polling and without moving your code into the Linux filesystem.</b></p>

<p align="center">
  <a href="https://github.com/BoazCohenJ/MntWatch/releases/latest/download/MntWatch.exe"><b>⬇ Download MntWatch.exe</b></a> ·
  <a href="https://boazcohenj.github.io/MntWatch/">Website</a> ·
  <a href="#how-it-works">How it works</a> ·
  <a href="#limits-read-these">Limits</a> ·
  <a href="#faq">FAQ</a>
</p>

You keep a project on `C:\`, edit it in a Windows editor, and run `npm run dev` in WSL 2. You save, and nothing reloads. inotify, the Linux API every file watcher is built on, never fires for files under `/mnt/c`. It's been [microsoft/WSL#4739](https://github.com/microsoft/WSL/issues/4739) since 2019 (660+ 👍), and the usual answers are "turn on polling in every tool" or "move your code into the Linux filesystem".

MntWatch is a small Windows tray app. Point it at a project folder and Linux watchers in that folder start hearing about changes, typically within 10 to 30 ms of the save:

![MntWatch self-test output](assets/screenshot-selftest.png)

## Features

- **Edits, new files and atomic saves made in Windows reach Linux watchers** as inotify events, with no polling.
- **Changes made from Linux fire too.** It turns out inotify on `/mnt/c` is broken for *every* writer, Linux programs included (see below); inside a MntWatch folder, Linux-side writes fire normally again.
- **Only the folders you pick are touched.** Everything else under `/mnt/c` stays exactly as WSL set it up, and a folder goes back to normal the moment MntWatch stops (even if it's killed).
- **Works whether your terminal runs as administrator or not.** WSL keeps a separate set of mounts for programs started from an elevated (administrator) window, so a folder mounted on one side is invisible on the other. MntWatch bridges both sides, so it doesn't matter which one MntWatch or your terminal runs on.
- **Never starts WSL by itself.** It waits until your distro is running, attaches, and detaches again on `wsl --shutdown`.
- **Built-in self-test.** `MntWatch.exe --self-test` (or *Run self-test* in the tray) first reproduces the bug on a temporary folder, then shows the fix with timings.
- **One small exe**, about 100 KB, plus a short shell script it runs in your distro. No driver, no service, nothing to install in Linux, nothing sent anywhere. Runs on the .NET Framework 4.8 that ships with Windows 10 and 11. MIT licensed.

## Install

1. Download [`MntWatch.exe`](https://github.com/BoazCohenJ/MntWatch/releases/latest/download/MntWatch.exe) from the [latest release](https://github.com/BoazCohenJ/MntWatch/releases/latest), put it somewhere permanent and run it.
2. Click the tray icon → **Add folder...** and pick your project (for example `C:\dev\my-app`).
3. **Restart your dev server once** (and `cd` back into the folder in open shells). Programs that were already inside the folder keep the old view until they restart.

Optional: *Start with Windows* in the same menu, and *WSL distro* if you don't want your default distro. Prefer a terminal? `MntWatch.exe --run C:\dev\my-app` does the same until Ctrl+C.

The exe isn't code-signed yet, so SmartScreen may show "Windows protected your PC". Click **More info → Run anyway**, or build it yourself (below). Release builds are compiled by [GitHub Actions](.github/workflows/build.yml) from the tagged source and come with a SHA-256 checksum.

**Requirements:** WSL 2 with a current kernel (`wsl --update`; MntWatch tells you if yours is too old to accept the cache flags it needs), and a folder on a local drive that WSL mounts (the usual `/mnt/c`, `/mnt/d`). Any distro works: the helper only needs `sh`, `stat`, `chown`, `xargs`, `awk` and `mount`, plus `nsenter` to also cover terminals running at the other elevation (see below).

## How it works

The bug isn't really about Windows. WSL mounts your drives over 9p with `cache=0x5`, a mode where the Linux kernel makes a **new inode every time a file is looked up**. An inotify watch is attached to an inode, so the watch is on one inode while every later read or write goes through a fresh one. No event ever reaches it, whoever made the change. ([Here's a 2026 repro](https://github.com/microsoft/WSL/issues/4739#issuecomment-4526928527) showing the same thing from inside Docker.)

MntWatch does two things for each folder you add:

1. **Overmounts just that folder** inside your distro with the same drvfs settings (owner, permissions, `metadata`, case handling) plus one extra cache bit, `0x2`, which makes the kernel keep one inode per file. With that alone, inotify works for changes made from Linux. File contents skip Linux's write cache (`directio`), so a nudge can't discard data that hasn't reached Windows yet.
2. **Forwards Windows changes.** The exe watches the folder with Windows' own change notifications. For every changed path, a helper in the distro sets the file's owner to the owner it already has (`chown`). That makes Linux refresh the file's size and timestamps from Windows and raise `IN_ATTRIB`, which watchers report as a change. The file's contents, permissions and read-only flag aren't touched. Then `pagedrop` drops what Linux had cached of the file's contents, because programs that memory-map files, like git, would keep getting the old ones. (On drives mounted with `metadata`, WSL stores that owner with the file, as it does for any `chown`.) When something is deleted or renamed in Windows and Linux still has the old name cached, the helper remounts the folder in place so Linux forgets it.
3. **Leaves `.git` folders on WSL's own mount.** Git replaces its files many times a second, always through the same lock file name, and a refresh in the middle of that can hand Linux the wrong file. So for `.git`, Linux keeps asking Windows every time, like it does without MntWatch.

| Windows change | What Linux watchers see |
|---|---|
| Edit or save | A change on that file (Node `fs.watch`: `change`; watchdog: `modified`) |
| New file | A change on the file and its folder; `fs.watch` reports it as new |
| Atomic save (temp file + rename) | A change on the file and its folder |
| Delete | A change on the folder (there's no way to fake `IN_DELETE`) |
| New folder | A change on its parent; see the limits below |

**Administrator and normal terminals.** WSL gives programs started from an elevated Windows process their own mount namespace in the same distro, separate from the one normal programs use. A mount made in one isn't seen in the other, so without help a dev server in an administrator terminal would watch the plain `/mnt/c` while MntWatch mounted the folder on the normal side ([issue #2](https://github.com/BoazCohenJ/MntWatch/issues/2)). The helper looks for WSL's other namespace every 1.5 seconds (it shows up when the first program starts on that side), mounts the folders there too with `nsenter`, and sends every nudge to both sides. `nsenter` comes with util-linux on Ubuntu and Debian and with busybox on Alpine. If it's missing, MntWatch logs that programs on the other side can't be bridged.

The helper ([`helper.sh`](src/MntWatch/helper.sh), about 400 lines, plus [`pagedrop`](src/MntWatch/pagedrop/pagedrop.c), a 4 KB program without dependencies that does the nudge and makes Linux forget cached contents) runs as root through `wsl.exe --user root`, because mounting needs it. It's sent over stdin each time MntWatch connects, and it unmounts everything it mounted as soon as MntWatch goes away.

## Limits (read these)

- **Linux sees new sizes as soon as MntWatch nudges them, not before.** With the extra cache bit, Linux keeps a file's size and timestamps until it's told to refresh them. MntWatch does that for every change Windows reports, usually 5 to 30 ms after the write. A Linux program that appends to a file in that window can overwrite what Windows just appended. In practice that only matters for two programs, one on each side, writing the same file at the same moment. Avoid that inside a watched folder.
- **Update if you have a version before 1.0.5.** With those, git in WSL could fail at random (`bad object`, `index file corrupt`, an empty-looking repo) or leave changes out of a commit, and with 1.0.3 and 1.0.4 files renamed in Linux stopped opening for every user but root. Versions before 1.0.4 could also stage old content of files over 32 KB, and versions before 1.0.3 could empty files written from Linux ([issue #3](https://github.com/BoazCohenJ/MntWatch/issues/3)). To check a repo you used in WSL, update, open a new shell and run `rm .git/index && git reset` in it (this only unstages what you had staged). Then `git status` lists what git missed, and `git log` shows if a commit is missing; `git reflog` still has those.
- **A file renamed in Linux can be mixed up with a new one under its old name, for a few ms.** If a program renames `a.tmp` to `a`, makes a new `a.tmp` right away and then opens `a` before MntWatch's nudge, Linux can give it `a.tmp`. This comes from how 9p caches names. `.git` folders aren't affected.
- **Linux programs that watch `.git` itself don't hear about git commands run in Windows**, the same as without MntWatch. Running git shows the right state.
- **Deleting a repo from Linux right after creating it can say "Device or resource busy"** (rarely; about 1 in 100 in tests). Run it again.
- **A file that a Linux program keeps memory-mapped stays old for every Linux program until it's let go**, then it's refreshed within a few seconds. The same goes for a file that a Windows program is still holding open: what it writes shows up in mapped reads once it closes the file.
- **Reading a file in the moment after Windows made it shorter can fail** with "No data available", until the nudge arrives a few ms later.
- **A file a Linux program has open for writing isn't refreshed until it's closed**, because a refresh could collide with its writes. If Windows changes that same file meanwhile, Linux watchers hear about it afterwards.
- **Folders with a comma or semicolon in their path can't be watched.** WSL can't mount them.
- **Reading big files again can be slower than on the plain mount**, because contents aren't cached in a watched folder.
- **Deletes show up as a folder change**, not as a delete. Dev servers that rescan on folder changes (Vite, webpack, anything on chokidar or Node's recursive `fs.watch`) handle this.
- **Folders created from Windows** are picked up by watchers that rescan (Node's `fs.watch`, chokidar). Watchers that only start watching a new subfolder when they get a real `IN_CREATE` (Python watchdog, Rust `notify`/watchfiles, Go fsnotify) won't see files inside a folder created from Windows until they restart. Files in existing folders are fine.
- **Go tools that ignore `Chmod` events** (some hot-reloaders do) won't react to Windows edits. Check their config for a "chmod"/"attrib" option.
- **Each change Linux makes is reported twice**: the real event, then one from MntWatch's nudge a few ms later. Watchers that compare timestamps (chokidar) drop the second one. Others may reload twice.
- **Docker Desktop bind mounts aren't covered.** Containers see the folder through Docker's own distro, not yours.
- **Not for `\\wsl$` or network drives.** Only local drives that WSL mounts.
- **A program started on the other side within about 1.5 seconds of that side's first process** (for example a dev server launched by the very command that opens a new administrator terminal) can start before the folder is mounted there. Restart it once and it's fine.
- **Keeps your distro running** while it's attached, since its helper is a process in it. Pause it from the tray to let WSL shut down when idle.

## FAQ

**Why not just poll (`CHOKIDAR_USEPOLLING=1`, `WATCHPACK_POLLING=true`, `usePolling`)?**
Polling works, but it costs CPU on big trees, adds a delay, and has to be set up in every tool, often in every project. With MntWatch, the default inotify mode works.

**Why not move the project into the Linux filesystem (`~/project`)?**
That's Microsoft's advice and the fastest setup, and if it works for you, do it. MntWatch is for when the files have to stay on Windows: Windows-only tools, a Windows editor without remote mode, sync folders, backups, or a repo shared with Windows builds.

**Is it safe? It runs a script as root.**
The script is in this repo and is sent fresh each time. It only runs `mount`/`umount` on the folders you added, `stat` and `chown` (to the owner a file already has) on paths Windows reported, `find` when Windows reports lost events, `ls` on `/proc` to see which files are being written, and `pagedrop`, which opens changed files for reading only. Its two binaries (x64 and ARM) are committed next to the source, and CI rebuilds them to check that they match. It never writes file contents and never deletes anything. The overmount is undone when MntWatch exits or is killed. A Linux program sitting *inside* the folder at that moment keeps the detached view until it exits; new shells get the normal mount immediately.

**Does it work with Vite / webpack / nodemon / Next.js / uvicorn / Django?**
Node's `fs.watch` (which chokidar, and so Vite, webpack and nodemon, are built on) and Python's watchdog were tested and get every edit. The specific dev servers weren't tested one by one yet. If yours doesn't reload, run the self-test and open an issue with its output.

**My terminal runs as administrator. Does MntWatch have to run as administrator too?**
No. Since 1.0.2 MntWatch bridges both sides, so either combination works. Before 1.0.2 both had to run at the same level. Tested on Windows 11 with MntWatch running normally and a watcher in an administrator terminal. The reverse uses the same code, but it hasn't been tested by hand.

**What did you test on?**
Windows 11, WSL 2.7.13, kernel 6.18.33.2, Alpine 3.24 and Ubuntu 24.04, Node 24 `fs.watch` (recursive) and Python watchdog: single edits, new files and folders, atomic saves, deletes, 3,000- and 20,000-file bursts (every file arrived), Linux-side writes (no feedback loop), `metadata` mounts, symlinks, killing MntWatch in the middle of a burst (folder unmounted), restarting the distro, and deleting and recreating a watched folder. Since 1.0.3 also git (commit, push, pull with rebase, checkout, reset, gc, then `git fsck`), `npm install` with every file compared on disk, SQLite, and appends while Windows touches the same file, each with WSL's normal writes and with cached writes forced on. Since 1.0.4 also random edits, renames, deletes, commits and branches from Windows while git and memory-mapped reads run in Linux, comparing every file, the git index and the branches with Windows afterwards. The ARM build of `pagedrop` was only run under emulation. Not yet tested: WSL 3, and kernels older than 6.18 (older ones that list `cache=mmap` instead of `cache=0x…` are refused with a "run wsl --update" message).

## Command line

```
MntWatch.exe                      Start in the tray
MntWatch.exe --run <folder>...    Bridge folders from a console until Ctrl+C (--distro <name>, --verbose)
MntWatch.exe --self-test          Reproduce the bug on a temp folder, then show the fix (--distro <name>)
MntWatch.exe --distros            List WSL distros, the default and which are running
```

Settings live in `%LOCALAPPDATA%\MntWatch\settings.ini` (one `folder=` line per folder), and the log is next to them.

## Build from source

```
dotnet test tests/MntWatch.Tests -c Release
dotnet build src/MntWatch -c Release
```

The exe lands in `src/MntWatch/bin/Release/net48/`. The planner (`Planner.cs`) and mount handling (`Drvfs.cs`) are free of I/O and unit-tested; `SelfTest.cs` is the end-to-end check against a real distro.

## Why this exists

"Hot reload doesn't work in WSL 2 on `/mnt/c`" is one of the longest-running WSL complaints: [microsoft/WSL#4739](https://github.com/microsoft/WSL/issues/4739), open since December 2019 with 660+ reactions, 180 comments and new reports in 2026, plus reports in other projects' trackers such as [Bun](https://github.com/oven-sh/bun/issues/4335) and [Zed](https://github.com/zed-industries/zed/issues/51340). There was no standalone fix, so I built one.

## License

[MIT](LICENSE). Not affiliated with Microsoft.
