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
            foreach (string f in Directory.GetFiles(_folder)) File.SetAttributes(f, FileAttributes.Normal);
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
