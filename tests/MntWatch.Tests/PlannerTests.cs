using System.Collections.Generic;
using System.Linq;
using MntWatch;
using Xunit;

namespace MntWatch.Tests;

public class PlannerTests
{
    private readonly Dictionary<string, FileStamp> _disk = new(System.StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _repos = new();
    private readonly Planner _p;

    public PlannerTests()
    {
        _p = new Planner(@"C:\dev\app", "/mnt/c/dev/app", path => _disk.TryGetValue(path, out var s) ? s : null,
            folder => _repos.Where(g => g.StartsWith(folder, System.StringComparison.OrdinalIgnoreCase)).ToList());
    }

    private const string Git = @"C:\dev\app\repo\.git";

    private void Repo(string git)
    {
        _repos.Add(git);
        _disk[git.Substring(0, git.Length - 5)] = _disk[git] = new FileStamp(1, -1, 0x10);
        Write(git + @"\HEAD", 1, 10);
    }

    private void Write(string path, long ticks, long length) => _disk[path] = new FileStamp(ticks, length, 0x20);

    [Fact]
    public void EditNudgesTheFile()
    {
        Write(@"C:\dev\app\src\main.ts", 1, 10);
        _p.Add(ChangeKind.Changed, @"C:\dev\app\src\main.ts");
        Assert.Equal(new[] { "/mnt/c/dev/app/src/main.ts" }, _p.Take().Paths);
    }

    [Fact]
    public void RepeatedEventsForOneSaveNudgeOnce()
    {
        Write(@"C:\dev\app\a.ts", 1, 10);
        _p.Add(ChangeKind.Changed, @"C:\dev\app\a.ts");
        _p.Add(ChangeKind.Changed, @"C:\dev\app\a.ts");
        Assert.Single(_p.Take().Paths);
        // Windows reports the same save again after the batch went out: Linux already has these attributes.
        _p.Add(ChangeKind.Changed, @"C:\dev\app\a.ts");
        Assert.Empty(_p.Take().Paths);
    }

    [Fact]
    public void ANewWriteIsNudgedEvenIfTheSizeStaysTheSame()
    {
        Write(@"C:\dev\app\a.ts", 1, 10);
        _p.Add(ChangeKind.Changed, @"C:\dev\app\a.ts");
        _p.Take();
        Write(@"C:\dev\app\a.ts", 2, 10);
        _p.Add(ChangeKind.Changed, @"C:\dev\app\a.ts");
        Assert.Single(_p.Take().Paths);
    }

    [Fact]
    public void FilesThatCantBeStatedAreStillNudged()
    {
        // Locked or just deleted: nudging costs little, missing a change would leave Linux stale.
        _p.Add(ChangeKind.Changed, @"C:\dev\app\locked.db");
        _p.Add(ChangeKind.Changed, @"C:\dev\app\locked.db");
        Assert.Equal(new[] { "/mnt/c/dev/app/locked.db" }, _p.Take().Paths);
    }

    [Fact]
    public void CreateNudgesParentThenFile()
    {
        Write(@"C:\dev\app\src\new.ts", 1, 0);
        _p.Add(ChangeKind.Created, @"C:\dev\app\src\new.ts");
        Assert.Equal(new[] { "/mnt/c/dev/app/src", "/mnt/c/dev/app/src/new.ts" }, _p.Take().Paths);
    }

    [Fact]
    public void CreateInTheRootNudgesTheRoot()
    {
        _p.Add(ChangeKind.Created, @"C:\dev\app\x.txt");
        Assert.Equal(new[] { "/mnt/c/dev/app", "/mnt/c/dev/app/x.txt" }, _p.Take().Paths);
    }

    [Fact]
    public void DeleteNudgesParentAndForgetsTheStamp()
    {
        Write(@"C:\dev\app\a.ts", 1, 10);
        _p.Add(ChangeKind.Changed, @"C:\dev\app\a.ts");
        _p.Take();
        _p.Add(ChangeKind.Deleted, @"C:\dev\app\a.ts");
        var (paths, gone) = _p.Take();
        Assert.Equal(new[] { "/mnt/c/dev/app" }, paths);
        Assert.Equal(new[] { "/mnt/c/dev/app/a.ts" }, gone);
        // Recreated with the very same stamp: still a change Linux must hear about.
        _p.Add(ChangeKind.Changed, @"C:\dev\app\a.ts");
        Assert.Single(_p.Take().Paths);
    }

    [Fact]
    public void AtomicSaveRenameNudgesTheFileAndForgetsTheTempName()
    {
        // Many editors write a temp file and rename it over the original.
        Write(@"C:\dev\app\src\a.ts", 5, 12);
        _p.Add(ChangeKind.Renamed, @"C:\dev\app\src\a.ts", @"C:\dev\app\src\a.ts~tmp");
        var (paths, gone) = _p.Take();
        Assert.Equal(new[] { "/mnt/c/dev/app/src", "/mnt/c/dev/app/src/a.ts" }, paths);
        Assert.Equal(new[] { "/mnt/c/dev/app/src/a.ts~tmp" }, gone);
    }

    [Fact]
    public void MoveBetweenFoldersNudgesBothParents()
    {
        _p.Add(ChangeKind.Renamed, @"C:\dev\app\b\x.ts", @"C:\dev\app\a\x.ts");
        var (paths, gone) = _p.Take();
        Assert.Equal(new[] { "/mnt/c/dev/app/a", "/mnt/c/dev/app/b", "/mnt/c/dev/app/b/x.ts" }, paths);
        Assert.Equal(new[] { "/mnt/c/dev/app/a/x.ts" }, gone);
    }

    [Fact]
    public void NodeModulesAreNotSkipped()
    {
        _p.Add(ChangeKind.Changed, @"C:\dev\app\node_modules\x\index.js");
        Assert.Single(_p.Take().Paths);
    }

    [Fact]
    public void NothingInsideAGitFolderIsNudged()
    {
        // A nudge between two of git's renames gives Linux the attributes of the wrong file (issue #3).
        Repo(Git);
        _p.FindGit();
        Assert.Equal(new[] { "/mnt/c/dev/app/repo/.git" }, _p.TakeGit());
        _p.Add(ChangeKind.Created, Git + @"\index.lock");
        _p.Add(ChangeKind.Changed, Git + @"\index.lock");
        _p.Add(ChangeKind.Renamed, Git + @"\index", Git + @"\index.lock");
        _p.Add(ChangeKind.Deleted, Git + @"\MERGE_HEAD");
        _p.Add(ChangeKind.Changed, Git);
        Assert.Equal(0, _p.Pending);
        _p.Add(ChangeKind.Changed, @"C:\dev\app\repo\.gitignore");
        _p.Add(ChangeKind.Changed, @"C:\dev\app\x.git\a");
        Assert.Equal(2, _p.Take().Paths.Count);
    }

    [Fact]
    public void AFileMovedOutOfAGitFolderIsNudged()
    {
        _p.Add(ChangeKind.Renamed, @"C:\dev\app\a", Git + @"\a");
        Assert.Equal(new[] { "/mnt/c/dev/app", "/mnt/c/dev/app/a" }, _p.Take().Paths);
        _p.Add(ChangeKind.Renamed, Git + @"\a", @"C:\dev\app\a");
        var (paths, gone) = _p.Take();
        Assert.Equal(new[] { "/mnt/c/dev/app" }, paths);
        Assert.Equal(new[] { "/mnt/c/dev/app/a" }, gone);
    }

    [Fact]
    public void ANewRepositoryCountsOnceItHasAHead()
    {
        _disk[Git] = new FileStamp(1, -1, 0x10);
        _p.Add(ChangeKind.Created, Git);
        _p.Add(ChangeKind.Created, Git + @"\config");
        Assert.False(_p.GitChanged);
        Repo(Git);
        _p.Add(ChangeKind.Created, Git + @"\HEAD");
        Assert.True(_p.GitChanged);
        Assert.Single(_p.TakeGit());
    }

    [Theory]
    [InlineData("HEAD")]
    [InlineData("config")]
    [InlineData("description")]
    public void ARepositoryBeingDeletedIsLetGoButAReplacedFileIsNot(string file)
    {
        Repo(Git);
        _p.FindGit();
        _p.TakeGit();
        Write(Git + "\\" + file, 2, 10);
        _p.Add(ChangeKind.Deleted, Git + "\\" + file); // Replaced: it's there again.
        Assert.False(_p.GitChanged);
        _disk.Remove(Git + "\\" + file);
        _p.Add(ChangeKind.Deleted, Git + "\\" + file);
        Assert.True(_p.GitChanged);
        Assert.Empty(_p.TakeGit());
    }

    [Fact]
    public void GitFoldersFollowARenamedParent()
    {
        Repo(Git);
        _p.FindGit();
        _p.TakeGit();
        _repos.Clear();
        Repo(@"C:\dev\app\new\.git");
        _p.Add(ChangeKind.Renamed, @"C:\dev\app\new", @"C:\dev\app\repo");
        Assert.True(_p.GitChanged);
        Assert.Equal(new[] { "/mnt/c/dev/app/new/.git" }, _p.TakeGit());
        _p.Add(ChangeKind.Deleted, @"C:\dev\app\new");
        Assert.Empty(_p.TakeGit());
    }

    [Fact]
    public void PathsOutsideTheFolderAreIgnored()
    {
        _p.Add(ChangeKind.Changed, @"C:\dev\application\x.ts");
        _p.Add(ChangeKind.Changed, @"D:\dev\app\x.ts");
        Assert.Empty(_p.Take().Paths);
    }

    [Fact]
    public void NamesTheHelperCantCarryAreDropped()
    {
        _p.Add(ChangeKind.Changed, "C:\\dev\\app\\bad\tname");
        Assert.Empty(_p.Take().Paths);
    }

    [Fact]
    public void PathCaseFromWindowsIsKeptButRootMatchesCaseInsensitively()
    {
        _p.Add(ChangeKind.Changed, @"c:\DEV\app\Src\Main.ts");
        Assert.Equal(new[] { "/mnt/c/dev/app/Src/Main.ts" }, _p.Take().Paths);
    }

    [Fact]
    public void LostEventsAskForASweepAndForgetStamps()
    {
        Write(@"C:\dev\app\a.ts", 1, 10);
        _p.Add(ChangeKind.Changed, @"C:\dev\app\a.ts");
        _p.Take();
        _p.LostEvents();
        Assert.True(_p.NeedsSweep);
        _p.Take();
        Assert.False(_p.NeedsSweep);
        _p.Add(ChangeKind.Changed, @"C:\dev\app\a.ts");
        Assert.Single(_p.Take().Paths);
    }

    [Fact]
    public void LostEventsAloneCountAsPending()
    {
        _p.LostEvents();
        // The sweep, and the .git folders that are looked for again.
        Assert.Equal(2, _p.Pending);
        _p.TakeGit();
        _p.Take();
        Assert.Equal(0, _p.Pending);
    }

    [Fact]
    public void AFileLinuxIsWritingWaitsUntilItsReleased()
    {
        _p.Add(ChangeKind.Changed, @"C:\dev\app\app.log");
        _p.Hold("/mnt/c/dev/app/app.log");
        _p.Add(ChangeKind.Changed, @"C:\dev\app\app.log");
        _p.Add(ChangeKind.Changed, @"C:\dev\app\other.ts");
        Assert.Equal(new[] { "/mnt/c/dev/app/other.ts" }, _p.Take().Paths);
        _p.ReleaseHeld();
        Assert.Equal(new[] { "/mnt/c/dev/app/app.log" }, _p.Take().Paths);
        Assert.Equal(0, _p.Held);
    }

    [Fact]
    public void DriveRootFolderMapsCleanly()
    {
        var p = new Planner(@"D:\", "/mnt/d", _ => null);
        p.Add(ChangeKind.Changed, @"D:\x\y.txt");
        Assert.Equal(new[] { "/mnt/d/x/y.txt" }, p.Take().Paths);
    }
}
