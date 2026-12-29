using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using MntWatch;
using Xunit;

namespace MntWatch.Tests;

// What can go wrong between a real WSL distro and Windows. These need a distro and return early on machines (and CI
// runners) without one, so run them on a PC with WSL before every release.
public class LiveTests : IDisposable
{
    private readonly string _distro = (Wsl.Installed() ?? new()).FirstOrDefault(d => !d.StartsWith("docker-desktop"));
    private readonly string _folder;

    public LiveTests()
    {
        string folder = Path.Combine(Path.GetTempPath(), "MntWatch-live-" + Guid.NewGuid().ToString("N").Substring(0, 8));
        Directory.CreateDirectory(folder);
        _folder = Paths.Resolve(folder);
    }

    public void Dispose()
    {
        try
        {
            foreach (string f in Directory.GetFiles(_folder, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(_folder, true);
        }
        catch (IOException)
        {
        }
    }

    private string Win(string name) => Path.Combine(_folder, name);

    private string Run(string script)
    {
        using var p = Bridge.StartScript(_distro, script + "\n", out var stdin);
        stdin.Close();
        string output = p.StandardOutput.ReadToEnd();
        Assert.True(p.WaitForExit(30000));
        return output.Trim();
    }

    private Session Watch(out string linux)
    {
        var session = new Session(_distro, new[] { _folder }, startWsl: true);
        session.Start();
        Assert.True(Until(() => session.Folders[0].State == FolderState.Active, 30), session.Folders[0].Message);
        linux = session.Folders[0].LinuxPath;
        return session;
    }

    private static bool Until(Func<bool> done, int seconds)
    {
        var sw = Stopwatch.StartNew();
        while (!done())
        {
            if (sw.Elapsed.TotalSeconds > seconds) return false;
            Thread.Sleep(50);
        }
        return true;
    }

    // Issue #3. ignoreqv makes any WSL version cache writes the way the reporter's seems to; without directio the
    // file ends up empty.
    [Theory]
    [InlineData(true, "11")]
    [InlineData(false, "0")]
    public void ANudgeDuringAWriteDoesntEmptyTheFile(bool directio, string expected)
    {
        if (_distro == null) return;
        using var bridge = Bridge.Start(_distro);
        var drive = Drvfs.FindDrive(bridge.DrvfsMounts, _folder);
        string target = Drvfs.ToLinux(drive, _folder);
        string options = Drvfs.OvermountOptions(drive);
        Assert.EndsWith(",directio", options);
        if (!directio) options = options.Replace(",directio", "");
        Assert.Null(bridge.Mount(target, _folder, options + ",ignoreqv"));
        Run($"cd '{target}'; exec 3> f; chown -h $(stat -c %u:%g f) f; echo 0123456789 >&3; stat f > /dev/null; exec 3>&-");
        bridge.Unmount(target);
        Assert.Equal(expected, new FileInfo(Win("f")).Length.ToString());
    }

    [Fact]
    public void ReadOnlyFlagsSetOrClearedInWindowsStay()
    {
        if (_distro == null) return;
        File.WriteAllText(Win("locked"), "x");
        File.WriteAllText(Win("unlocked"), "x");
        File.SetAttributes(Win("unlocked"), FileAttributes.ReadOnly);
        using var session = Watch(out string linux);
        Run($"stat '{linux}/locked' '{linux}/unlocked'");
        File.SetAttributes(Win("locked"), FileAttributes.ReadOnly);
        File.SetAttributes(Win("unlocked"), FileAttributes.Normal);
        Assert.True(Until(() => Run($"stat -c %a '{linux}/locked'") == "555", 5));
        Thread.Sleep(500);
        Assert.True(File.GetAttributes(Win("locked")).HasFlag(FileAttributes.ReadOnly));
        Assert.False(File.GetAttributes(Win("unlocked")).HasFlag(FileAttributes.ReadOnly));
    }

    [Fact]
    public void DeletedFilesAndRenamedFoldersDontLinger()
    {
        if (_distro == null) return;
        File.WriteAllText(Win("gone"), "x");
        Directory.CreateDirectory(Win("before"));
        File.WriteAllText(Win(@"before\inner"), "inside");
        using var session = Watch(out string linux);
        Run($"cd '{linux}'; cat gone before/inner; ls -l . before");
        File.Delete(Win("gone"));
        Directory.Move(Win("before"), Win("after"));
        Assert.True(Until(() => Run($"cd '{linux}'; [ -e gone ] || [ -e before ] || cat after/inner") == "inside", 5));
    }

    // git maps files above 32 KB. Linux kept the old pages of those (or zeros past the old end), so git add stored
    // what the file held before the edit in Windows, and new branches in a big packed-refs didn't exist.
    [Theory]
    [InlineData(100_000, false)]
    [InlineData(150_000, false)]
    [InlineData(40_000, false)]
    [InlineData(100_000, true)]
    [InlineData(150_000, true)]
    public void MappedFilesShowWhatWindowsWrote(int newLength, bool replaced)
    {
        if (_distro == null) return;
        File.WriteAllText(Win("big file"), new string('a', 100_000));
        using var session = Watch(out string linux);
        Assert.Equal("100000 a", SelfTest.MappedInDistro(_distro, linux + "/big file"));
        File.WriteAllText(Win(replaced ? "new" : "big file"), new string('b', newLength));
        if (replaced) File.Replace(Win("new"), Win("big file"), null);
        Thread.Sleep(500);
        Assert.Equal(newLength + " b", SelfTest.MappedInDistro(_distro, linux + "/big file"));
    }

    /// <summary>
    /// Runs a script as a normal user. Issue #3 came back twice because tests ran as root, the user the helper has too.
    /// </summary>
    private string RunAsUser(string script)
    {
        File.WriteAllText(Win("script.sh"), script.Replace("\r\n", "\n") + "\n");
        using var bridge = Bridge.Start(_distro);
        string path = Drvfs.ToLinux(Drvfs.FindDrive(bridge.DrvfsMounts, _folder), Win("script.sh"));
        string output = Run($"u=$(awk -F: '$3 >= 1000 && $3 < 60000 {{ print $1; exit }}' /etc/passwd); [ -n \"$u\" ] || {{ adduser -D mwtest || useradd -m mwtest; u=mwtest; }} 2> /dev/null; " +
                            $"cp '{path}' /tmp/mw-script; chmod 755 /tmp/mw-script; su \"$u\" -c 'sh /tmp/mw-script' 2>&1");
        return output;
    }

    // 9p kept using the old name for a file renamed in Linux, for every user but root.
    [Fact]
    public void FilesRenamedInLinuxOpenForNormalUsers()
    {
        if (_distro == null) return;
        using var session = Watch(out string linux);
        string output = RunAsUser($"cd '{linux}'; for i in 1 2 3 4 5 6 7 8; do echo hi > f$i.tmp; mv f$i.tmp f$i; mkdir -p d$i/s; echo hi > d$i/s/x; mv d$i e$i; done\n" +
                                  "sleep 2; for i in 1 2 3 4 5 6 7 8; do cat f$i e$i/s/x; done | grep -c hi");
        Assert.EndsWith("16", output);
    }

    // Every git command renames a lock file, always with the same name, while the last change is being nudged.
    [Fact]
    public void GitWorksForNormalUsersWhileItsFilesChange()
    {
        if (_distro == null || Run("command -v git") == "") return;
        Directory.CreateDirectory(Win(@"known\.git\refs"));
        Directory.CreateDirectory(Win(@"known\.git\objects"));
        File.WriteAllText(Win(@"known\.git\HEAD"), "ref: refs/heads/main\n");
        using var session = Watch(out string linux);
        string output = RunAsUser($"cd '{linux}'; export HOME=/tmp GIT_AUTHOR_NAME=a GIT_AUTHOR_EMAIL=a GIT_COMMITTER_NAME=a GIT_COMMITTER_EMAIL=a\n" +
                                  "g() { git -c safe.directory='*' \"$@\"; }; g init -q made\n" +
                                  "for r in known made; do cd $r; for i in 1 2 3 4 5 6 7 8 9 10 11 12; do echo $i > f; g add f; g commit -qm $i; g branch b$i; done; g fsck --no-dangling --no-progress; cd ..; done\n" +
                                  "for r in known made; do g -C $r rev-list --count HEAD; done");
        Assert.Equal("12\n12", output);
    }

    [Fact]
    public void GitFoldersFollowTheirRepositories()
    {
        if (_distro == null) return;
        void Repo(string name)
        {
            Directory.CreateDirectory(Win(name + @"\.git"));
            File.WriteAllText(Win(name + @"\.git\HEAD"), "x");
        }
        string Mounts(string linux) => Run($"grep -o ' {linux}/[^ ]*' /proc/mounts | sed 's|.*{linux}/||' | sort | tr '\\n' ' '");
        Repo("a b");
        using (var session = Watch(out string linux))
        {
            Assert.True(Until(() => Mounts(linux) == "a\\040b/.git", 5), Mounts(linux));
            Repo("new");
            Assert.True(Until(() => Mounts(linux) == "a\\040b/.git new/.git", 5), Mounts(linux));
            Directory.Move(Win("new"), Win("moved"));
            Assert.True(Until(() => Mounts(linux) == "a\\040b/.git moved/.git", 5), Mounts(linux));
            File.WriteAllText(Win(@"moved\.git\HEAD"), "from windows");
            Assert.Equal("from windows", Run($"cat '{linux}/moved/.git/HEAD'"));
            Run($"mv '{linux}/moved' '{linux}/again'");
            Assert.True(Until(() => Mounts(linux) == "a\\040b/.git again/.git", 5), Mounts(linux));
            Assert.Equal("from windows", Run($"cat '{linux}/again/.git/HEAD'"));
            Directory.Delete(Win("again"), true);
            Assert.True(Until(() => Mounts(linux) == "a\\040b/.git", 5), Mounts(linux));
        }
        Assert.Equal("0", Run($"grep -c '{Path.GetFileName(_folder)}\\|mntwatch' /proc/mounts"));
    }

    [Fact]
    public void FilesLinuxIsWritingAreNudgedOnlyOnceClosed()
    {
        if (_distro == null) return;
        using var bridge = Bridge.Start(_distro);
        var drive = Drvfs.FindDrive(bridge.DrvfsMounts, _folder);
        string target = Drvfs.ToLinux(drive, _folder);
        Assert.Null(bridge.Mount(target, _folder, Drvfs.OvermountOptions(drive)));
        File.WriteAllText(Win("app log"), "");
        File.WriteAllText(Win("read"), "");
        using var writer = Bridge.StartScript(_distro, $"exec 3>> '{target}/app log' 4< '{target}/read'; echo OPEN; cat > /dev/null\n", out var writerIn);
        Assert.Equal("OPEN", writer.StandardOutput.ReadLine());

        var held = new List<string>();
        int nudged = -1;
        bridge.Held += (_, p) => { lock (held) held.Add(p); };
        bridge.Acked += (_, n) => nudged = n;
        bridge.Nudge(target, new[] { target + "/app log", target + "/read" }, new string[0], bridge.NextSeq());
        Assert.True(Until(() => nudged >= 0, 10));
        Assert.Equal(1, nudged);
        lock (held) Assert.Equal(new[] { target + "/app log" }, held);

        writerIn.Close();
        Assert.True(writer.WaitForExit(10000));
        nudged = -1;
        bridge.Nudge(target, new[] { target + "/app log" }, new string[0], bridge.NextSeq());
        Assert.True(Until(() => nudged >= 0, 10));
        Assert.Equal(1, nudged);
    }

    [Fact]
    public void AFolderThatIsDeletedAndMadeAgainGoesLiveAgain()
    {
        if (_distro == null) return;
        File.WriteAllText(Win("a"), "1");
        using var session = Watch(out string linux);
        Directory.Delete(_folder, true);
        Assert.True(Until(() => session.Folders[0].State == FolderState.Error, 10));
        Directory.CreateDirectory(_folder);
        File.WriteAllText(Win("a"), "1");
        Assert.True(Until(() => session.Folders[0].State == FolderState.Active, 10));
        Run($"stat '{linux}/a'");
        File.WriteAllText(Win("a"), "12345");
        Assert.True(Until(() => Run($"stat -c %s '{linux}/a'") == "5", 5));
    }

    [Fact]
    public void TheHelperUnmountsEvenWhenNobodyReadsItsAnswers()
    {
        if (_distro == null) return;
        var drive = default(DrvfsMount);
        using (var probe = Bridge.Start(_distro)) drive = Drvfs.FindDrive(probe.DrvfsMounts, _folder);
        string target = Drvfs.ToLinux(drive, _folder);
        // What a killed MntWatch leaves behind: commands still in the pipe, and an output pipe with no reader.
        string script = Bridge.HelperScript();
        string left = Run(
            "h=$(mktemp); cat > $h <<'MWEOF'\n" + script + "\nMWEOF\n" +
            $"{{ printf 'MOUNT\\t%s\\t%s\\t%s\\n' '{target}' '{_folder}' '{Drvfs.OvermountOptions(drive)}'; sleep 1; " +
            $"for i in 1 2 3 4; do printf 'N\\t%s\\nF\\t%s\\t%s\\n' '{target}' '{target}' $i; done; sleep 1; }} | sh $h | sed -n '/OK.MOUNT/{{p;q}}' > /tmp/mw-reply; grep -c MOUNT /tmp/mw-reply\n" +
            $"sleep 1; grep -c ' {target} ' /proc/mounts");
        Assert.Equal("1\n0", left); // Mounted, then unmounted.
    }
}
