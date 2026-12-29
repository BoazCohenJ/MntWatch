**Please update: with earlier versions, git in WSL could break or leave changes out of a commit.**

Fixed in 1.0.5 ([#3](https://github.com/BoazCohenJ/MntWatch/issues/3)):

- With 1.0.3 and 1.0.4, files renamed in Linux stopped opening for normal users ("No such file or directory"). Git does this all the time, so it showed up as `fatal: bad object`.
- With all earlier versions, git in WSL could fail at random (`index file corrupt`, an empty-looking repo) or miss changes, because MntWatch refreshed git's files while git was replacing them. `.git` folders now stay on WSL's own mount, so git works there as it does without MntWatch.

To check a repo you used in WSL: update, open a new shell and run `rm .git/index && git reset` in it. This doesn't touch your files, it only unstages what you had staged. Then `git status` lists what git missed, and `git log` shows if a commit is missing. `git reflog` still has those.

Known limit: Linux programs that watch `.git` itself don't hear about git commands you run in Windows, the same as without MntWatch.

---

**Download `MntWatch.exe` below and run it.** No installer and no runtime to install: it uses .NET Framework 4.8, which is already part of Windows 10 and 11. It sits in the tray; click the icon, choose **Add folder...**, pick your project on `C:\` and restart your dev server once. Linux file watchers in WSL 2 then see the files you edit in Windows.

Try `MntWatch.exe --self-test` first: it reproduces the bug on a temporary folder, then shows the fix with timings.

This build was compiled by GitHub Actions from the tagged source; the `.sha256` file lets you verify it.

Windows SmartScreen may say "Windows protected your PC" because the exe isn't code-signed yet. Click **More info → Run anyway**, or build it yourself with `dotnet build src/MntWatch -c Release`.
