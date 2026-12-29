**Please update: earlier versions could damage files in a watched folder.**

Fixed in 1.0.3:

- Files written from Linux could end up empty on WSL setups that cache writes, for example git's `ORIG_HEAD` ([#3](https://github.com/BoazCohenJ/MntWatch/issues/3)). A line appended to a file that a Linux program keeps open could also be lost, though rarely.
- Read-only flags set or cleared in Windows were undone, and so were `chmod` changes made outside the watched mount on drives with `metadata`.
- Files deleted in Windows kept existing for Linux, and folders renamed in Windows couldn't be opened under their new name.
- Killing MntWatch during a burst of changes left the folder mounted.
- A watched folder that was deleted and created again stopped updating. It now goes live again by itself.

Also: MntWatch starts about 90% fewer processes in an idle distro, and the self-test checks that files stay intact.

After updating, run `git status` and `git fsck` in repos you had in a watched folder, and look for files that are unexpectedly empty.

---

**Download `MntWatch.exe` below and run it.** No installer and no runtime to install: it uses .NET Framework 4.8, which is already part of Windows 10 and 11. It sits in the tray; click the icon, choose **Add folder...**, pick your project on `C:\` and restart your dev server once. Linux file watchers in WSL 2 then see the files you edit in Windows.

Try `MntWatch.exe --self-test` first: it reproduces the bug on a temporary folder, then shows the fix with timings.

This build was compiled by GitHub Actions from the tagged source; the `.sha256` file lets you verify it.

Windows SmartScreen may say "Windows protected your PC" because the exe isn't code-signed yet. Click **More info → Run anyway**, or build it yourself with `dotnet build src/MntWatch -c Release`.
