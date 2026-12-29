**Please update: with earlier versions, git in WSL could commit old content.**

Fixed in 1.0.4:

- After you edited a file over 32 KB in Windows, Linux programs that memory-map files kept getting the old content, or zeros where the file had grown. Git does this, so in WSL it could say there was nothing to commit, or stage the old content. Files on disk were never wrong.
- In repos with many branches, a branch fetched or made in Windows could stay invisible to git in WSL until MntWatch was paused ([#3](https://github.com/BoazCohenJ/MntWatch/issues/3)).

The self-test now checks this too.

To check a repo you had in a watched folder: update, open a new shell and run `rm .git/index && git reset` in it, then `git status` lists anything git had missed. This doesn't touch your files, it only unstages what you had staged. `git status` alone and `git fsck` don't show it.

If you come from 1.0.2 or older, 1.0.3 also fixed files being emptied, see [its notes](https://github.com/BoazCohenJ/MntWatch/releases/tag/v1.0.3).

---

**Download `MntWatch.exe` below and run it.** No installer and no runtime to install: it uses .NET Framework 4.8, which is already part of Windows 10 and 11. It sits in the tray; click the icon, choose **Add folder...**, pick your project on `C:\` and restart your dev server once. Linux file watchers in WSL 2 then see the files you edit in Windows.

Try `MntWatch.exe --self-test` first: it reproduces the bug on a temporary folder, then shows the fix with timings.

This build was compiled by GitHub Actions from the tagged source; the `.sha256` file lets you verify it.

Windows SmartScreen may say "Windows protected your PC" because the exe isn't code-signed yet. Click **More info → Run anyway**, or build it yourself with `dotnet build src/MntWatch -c Release`.
