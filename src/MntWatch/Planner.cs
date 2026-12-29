using System;
using System.Collections.Generic;

namespace MntWatch;

internal enum ChangeKind
{
    Changed,
    Created,
    Deleted,
    Renamed,
}

/// <summary>What Windows says a file looks like now: enough to tell a real change from a repeated event.</summary>
internal readonly struct FileStamp : IEquatable<FileStamp>
{
    public readonly long LastWriteTicks;
    public readonly long Length;
    public readonly int Attributes;

    public FileStamp(long lastWriteTicks, long length, int attributes)
    {
        LastWriteTicks = lastWriteTicks;
        Length = length;
        Attributes = attributes;
    }

    public bool Equals(FileStamp other) =>
        LastWriteTicks == other.LastWriteTicks && Length == other.Length && Attributes == other.Attributes;

    public override bool Equals(object obj) => obj is FileStamp other && Equals(other);

    public override int GetHashCode() => LastWriteTicks.GetHashCode() ^ Length.GetHashCode() ^ Attributes;
}

/// <summary>
/// Decides which Linux paths to nudge for each change Windows reports in a watched folder. Kept free of I/O so
/// it can be unit tested: the caller passes a stamp lookup and collects the batch.
///
/// Every reported path is nudged, including node_modules, except what's inside a .git folder. Those are only kept track
/// of here: the helper keeps them on WSL's own mount, where Linux always asks Windows (issue #3). While a folder is overmounted, Linux keeps
/// file attributes cached until they're nudged, so skipping a path would leave its size and mtime stale there.
/// The one thing that's skipped is a repeat Changed event for a file whose stamp hasn't moved since the last
/// nudge: Windows often reports one save two or three times, and Linux already has those attributes.
/// </summary>
internal sealed class Planner
{
    // Bounds memory on huge trees; forgetting a stamp only costs one extra nudge.
    private const int MaxRemembered = 50_000;

    private readonly string _windowsRoot;
    private readonly string _linuxRoot;
    private readonly Func<string, FileStamp?> _stamp;
    private readonly Dictionary<string, FileStamp> _sent = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _batch = new(StringComparer.Ordinal);
    private readonly List<string> _order = new();
    private readonly HashSet<string> _gone = new(StringComparer.Ordinal);
    private readonly HashSet<string> _held = new(StringComparer.Ordinal);

    private readonly HashSet<string> _git = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string, IEnumerable<string>> _findGit;

    /// <param name="findGit">Lists the .git folders at or below a Windows folder.</param>
    public Planner(string windowsRoot, string linuxRoot, Func<string, FileStamp?> stamp, Func<string, IEnumerable<string>> findGit = null)
    {
        _findGit = findGit ?? (_ => Array.Empty<string>());
        _windowsRoot = windowsRoot.TrimEnd('\\');
        _linuxRoot = linuxRoot.TrimEnd('/');
        if (_linuxRoot.Length == 0) _linuxRoot = "/";
        _stamp = stamp;
    }

    public int Pending => _order.Count + _gone.Count + (NeedsSweep ? 1 : 0) + (GitChanged ? 1 : 0);

    /// <summary>Files a Linux program is writing. They're left alone until ReleaseHeld queues them again.</summary>
    public int Held => _held.Count;

    public void Hold(string linuxPath)
    {
        _held.Add(linuxPath);
        if (_batch.Remove(linuxPath)) _order.Remove(linuxPath);
    }

    public void ReleaseHeld()
    {
        foreach (string p in _held)
            if (_batch.Add(p)) _order.Add(p);
        _held.Clear();
    }

    /// <summary>Set when Windows lost events (its buffer overflowed); the whole folder needs a sweep.</summary>
    public bool NeedsSweep { get; private set; }

    public string LinuxRoot => _linuxRoot;

    /// <summary>The .git folders aren't the ones the helper was last told about.</summary>
    public bool GitChanged { get; private set; }

    /// <summary>Every .git folder there is now, as Linux paths.</summary>
    public List<string> TakeGit()
    {
        GitChanged = false;
        var result = new List<string>();
        foreach (string g in _git)
            if (Sendable(g) is string linux) result.Add(linux);
        return result;
    }

    public void FindGit()
    {
        _git.RemoveWhere(g => _stamp(g + "\\HEAD") == null);
        _git.UnionWith(_findGit(_windowsRoot + "\\"));
        GitChanged = true;
    }

    /// <summary>The .git folder a path is or is in, or null.</summary>
    private string GitFolder(string windowsPath)
    {
        if (!windowsPath.StartsWith(_windowsRoot + "\\", StringComparison.OrdinalIgnoreCase)) return null;
        int at = (windowsPath + "\\").IndexOf("\\.git\\", _windowsRoot.Length, StringComparison.OrdinalIgnoreCase);
        return at < 0 ? null : windowsPath.Substring(0, at + 5);
    }

    /// <summary>Keeps _git up to date. Returns true for a path inside a .git folder, which needs nothing else.</summary>
    private bool TrackGit(string path, bool gone)
    {
        string git = GitFolder(path);
        if (git != null && path.Length > git.Length)
        {
            string head = git + "\\HEAD", name = path.Substring(git.Length + 1);
            if (_git.Contains(git))
            {
                // Someone is deleting the repository. Linux can't delete a folder with a mount on it, so take that off
                // while the rest of the files go.
                // Git replaces HEAD and config, but never leaves them out.
                if (gone && (name == "HEAD" || name == "config" || name == "description") && _stamp(path) == null)
                    GitChanged |= _git.Remove(git);
            }
            else if (!gone && _stamp(head) != null)
            {
                GitChanged |= _git.Add(git);
            }
            return true;
        }
        if (gone)
        {
            if (_git.RemoveWhere(g => g.Equals(path, StringComparison.OrdinalIgnoreCase) ||
                                      g.StartsWith(path + "\\", StringComparison.OrdinalIgnoreCase)) > 0) GitChanged = true;
        }
        else if (_stamp(path) is FileStamp s && s.Length < 0)
        {
            foreach (string g in _findGit(path))
            {
                _git.Add(g);
                // Also when it was known: a folder that came back needs its mount checked.
                GitChanged = true;
            }
        }
        return false;
    }

    public void Add(ChangeKind kind, string windowsPath, string oldWindowsPath = null)
    {
        if (kind == ChangeKind.Renamed && oldWindowsPath != null)
        {
            bool from = TrackGit(oldWindowsPath, true), to = TrackGit(windowsPath, false);
            if (from && to) return;
            if (from) oldWindowsPath = null;
            if (to)
            {
                kind = ChangeKind.Deleted;
                windowsPath = oldWindowsPath;
            }
        }
        else if (kind == ChangeKind.Changed ? GitFolder(windowsPath) is string g && (TrackGit(g + "\\x", false) || true)
                                            : TrackGit(windowsPath, kind == ChangeKind.Deleted))
        {
            return;
        }
        switch (kind)
        {
            case ChangeKind.Changed:
                var stamp = _stamp(windowsPath);
                if (stamp is FileStamp now)
                {
                    if (_sent.TryGetValue(windowsPath, out var last) && last.Equals(now)) return;
                    Remember(windowsPath, now);
                }
                Queue(windowsPath);
                break;
            case ChangeKind.Created:
                Queue(Parent(windowsPath));
                Queue(windowsPath);
                if (_stamp(windowsPath) is FileStamp created) Remember(windowsPath, created);
                break;
            case ChangeKind.Deleted:
                // The parent tells directory watchers to rescan.
                Queue(Parent(windowsPath));
                Gone(windowsPath);
                _sent.Remove(windowsPath);
                break;
            case ChangeKind.Renamed:
                if (oldWindowsPath != null)
                {
                    Queue(Parent(oldWindowsPath));
                    Gone(oldWindowsPath);
                    _sent.Remove(oldWindowsPath);
                }
                Queue(Parent(windowsPath));
                Queue(windowsPath);
                if (_stamp(windowsPath) is FileStamp renamed) Remember(windowsPath, renamed);
                break;
        }
    }

    public void LostEvents()
    {
        NeedsSweep = true;
        _sent.Clear();
        FindGit();
    }

    /// <summary>Returns the queued Linux paths in arrival order, and those Windows deleted or renamed away, and empties the queue.</summary>
    public (List<string> Paths, List<string> Gone) Take()
    {
        var result = (new List<string>(_order), new List<string>(_gone));
        _order.Clear();
        _batch.Clear();
        _gone.Clear();
        NeedsSweep = false;
        return result;
    }

    /// <summary>C:\dev\app\src\a.ts -> /mnt/c/dev/app/src/a.ts, or null for paths outside the folder.</summary>
    public string ToLinux(string windowsPath)
    {
        if (windowsPath == null) return null;
        string p = windowsPath.TrimEnd('\\');
        if (p.Equals(_windowsRoot, StringComparison.OrdinalIgnoreCase)) return _linuxRoot;
        if (!p.StartsWith(_windowsRoot + "\\", StringComparison.OrdinalIgnoreCase)) return null;
        string rel = p.Substring(_windowsRoot.Length + 1).Replace('\\', '/');
        return (_linuxRoot == "/" ? "" : _linuxRoot) + "/" + rel;
    }

    private string Parent(string windowsPath)
    {
        string p = windowsPath.TrimEnd('\\');
        int slash = p.LastIndexOf('\\');
        return slash < 0 ? _windowsRoot : p.Substring(0, slash);
    }

    private void Queue(string windowsPath)
    {
        string linux = Sendable(windowsPath);
        if (linux != null && !_held.Contains(linux) && _batch.Add(linux)) _order.Add(linux);
    }

    private void Gone(string windowsPath)
    {
        string linux = Sendable(windowsPath);
        if (linux != null) _gone.Add(linux);
    }

    // The helper reads one command per line, tab separated; such names can't be sent (and are very rare).
    private string Sendable(string windowsPath)
    {
        string linux = ToLinux(windowsPath);
        return linux == null || linux.IndexOfAny(new[] { '\n', '\r', '\t' }) >= 0 ? null : linux;
    }

    private void Remember(string windowsPath, FileStamp stamp)
    {
        if (_sent.Count >= MaxRemembered) _sent.Clear();
        _sent[windowsPath] = stamp;
    }
}
