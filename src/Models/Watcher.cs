using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SourceGit.Models
{
    public class Watcher : IDisposable
    {
        public class LockContext : IDisposable
        {
            public LockContext(Watcher target)
            {
                _target = target;
                Interlocked.Increment(ref _target._lockCount);
            }

            public void Dispose()
            {
                Interlocked.Decrement(ref _target._lockCount);

                // Events caused by the operation that held this lock may still be in flight.
                var desired = DateTime.Now.AddSeconds(3).ToFileTime();
                if (Interlocked.Read(ref _target._overflowNoticeTime) < desired)
                    Interlocked.Exchange(ref _target._overflowNoticeTime, desired);
            }

            private Watcher _target;
        }

        public Watcher(IRepository repo, string fullpath, string gitDir)
        {
            _repo = repo;
            _root = new DirectoryInfo(fullpath).FullName;
            _watchers = new List<FileSystemWatcher>();

            var testGitDir = new DirectoryInfo(Path.Combine(fullpath, ".git")).FullName;
            var desiredDir = new DirectoryInfo(gitDir).FullName;
            if (testGitDir.Equals(desiredDir, StringComparison.Ordinal))
            {
                var combined = new FileSystemWatcher();
                combined.Path = fullpath;
                combined.Filter = "*";
                combined.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.DirectoryName | NotifyFilters.FileName;
                combined.IncludeSubdirectories = true;
                if (OperatingSystem.IsWindows())
                    combined.InternalBufferSize = 64 * 1024;
                combined.Created += OnRepositoryChanged;
                combined.Renamed += OnRepositoryChanged;
                combined.Changed += OnRepositoryChanged;
                combined.Deleted += OnRepositoryChanged;
                combined.Error += OnWatcherError;
                combined.EnableRaisingEvents = false;

                _watchers.Add(combined);
            }
            else
            {
                var wc = new FileSystemWatcher();
                wc.Path = fullpath;
                wc.Filter = "*";
                wc.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.DirectoryName | NotifyFilters.FileName;
                wc.IncludeSubdirectories = true;
                if (OperatingSystem.IsWindows())
                    wc.InternalBufferSize = 64 * 1024;
                wc.Created += OnWorkingCopyChanged;
                wc.Renamed += OnWorkingCopyChanged;
                wc.Changed += OnWorkingCopyChanged;
                wc.Deleted += OnWorkingCopyChanged;
                wc.Error += OnWatcherError;
                wc.EnableRaisingEvents = false;

                var git = new FileSystemWatcher();
                git.Path = gitDir;
                git.Filter = "*";
                git.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.DirectoryName | NotifyFilters.FileName;
                git.IncludeSubdirectories = true;
                if (OperatingSystem.IsWindows())
                    git.InternalBufferSize = 64 * 1024;
                git.Created += OnGitDirChanged;
                git.Renamed += OnGitDirChanged;
                git.Changed += OnGitDirChanged;
                git.Deleted += OnGitDirChanged;
                git.Error += OnWatcherError;
                git.EnableRaisingEvents = false;

                _watchers.Add(wc);
                _watchers.Add(git);
            }

            _timer = new Timer(Tick, null, 100, 100);

            // Starts filesystem watchers in another thread to avoid UI blocking
            Task.Run(() =>
            {
                foreach (var watcher in _watchers)
                {
                    try
                    {
                        watcher.EnableRaisingEvents = true;
                    }
                    catch
                    {
                        // May fail if disposed or the path is temporarily unavailable. Retry once.
                        try
                        {
                            Thread.Sleep(500);
                            watcher.EnableRaisingEvents = true;
                        }
                        catch
                        {
                            // Give up. Manual refresh (F5) still works.
                        }
                    }
                }
            });
        }

        public IDisposable Lock()
        {
            return new LockContext(this);
        }

        /// <summary>
        ///     Inactive repositories (not shown in the active tab) still collect changes, but do not refresh
        ///     anything until they become active again.
        /// </summary>
        public void SetActive(bool active)
        {
            _isActive = active;
        }

        public void MarkBranchUpdated()
        {
            Interlocked.Exchange(ref _updateBranch, 0);
            Interlocked.Exchange(ref _updateWC, 0);
        }

        public void MarkTagUpdated()
        {
            Interlocked.Exchange(ref _updateTags, 0);
        }

        public void MarkWorkingCopyUpdated()
        {
            Interlocked.Exchange(ref _updateWC, 0);
        }

        public void MarkStashUpdated()
        {
            Interlocked.Exchange(ref _updateStashes, 0);
        }

        public void MarkSubmodulesUpdated()
        {
            Interlocked.Exchange(ref _updateSubmodules, 0);
        }

        public void Dispose()
        {
            foreach (var watcher in _watchers)
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
            }

            _watchers.Clear();
            _timer.Dispose();
            _timer = null;
        }

        private void Tick(object sender)
        {
            if (Interlocked.Read(ref _lockCount) > 0)
                return;

            if (!_isActive)
            {
                CheckDirtyStateWhileInactive();
                return;
            }

            var now = DateTime.Now.ToFileTime();
            var refreshCommits = false;
            var refreshSubmodules = false;
            var refreshWC = false;

            var oldUpdateBranch = Interlocked.Exchange(ref _updateBranch, -1);
            if (oldUpdateBranch > 0)
            {
                if (now > oldUpdateBranch)
                {
                    refreshCommits = true;
                    refreshSubmodules = _repo.MayHaveSubmodules();
                    refreshWC = true;

                    _repo.RefreshBranches();
                    _repo.RefreshWorktrees();
                }
                else
                {
                    Interlocked.CompareExchange(ref _updateBranch, oldUpdateBranch, -1);
                }
            }

            if (refreshWC)
            {
                Interlocked.Exchange(ref _updateWC, -1);
                _repo.RefreshWorkingCopyChanges();
            }
            else
            {
                var oldUpdateWC = Interlocked.Exchange(ref _updateWC, -1);
                if (oldUpdateWC > 0)
                {
                    if (now > oldUpdateWC)
                        _repo.RefreshWorkingCopyChanges();
                    else
                        Interlocked.CompareExchange(ref _updateWC, oldUpdateWC, -1);
                }
            }

            if (refreshSubmodules)
            {
                Interlocked.Exchange(ref _updateSubmodules, -1);
                _repo.RefreshSubmodules();
            }
            else
            {
                var oldUpdateSubmodule = Interlocked.Exchange(ref _updateSubmodules, -1);
                if (oldUpdateSubmodule > 0)
                {
                    if (now > oldUpdateSubmodule)
                        _repo.RefreshSubmodules();
                    else
                        Interlocked.CompareExchange(ref _updateSubmodules, oldUpdateSubmodule, -1);
                }
            }

            var oldUpdateStashes = Interlocked.Exchange(ref _updateStashes, -1);
            if (oldUpdateStashes > 0)
            {
                if (now > oldUpdateStashes)
                    _repo.RefreshStashes();
                else
                    Interlocked.CompareExchange(ref _updateStashes, oldUpdateStashes, -1);
            }

            var oldUpdateTags = Interlocked.Exchange(ref _updateTags, -1);
            if (oldUpdateTags > 0)
            {
                if (now > oldUpdateTags)
                {
                    refreshCommits = true;
                    _repo.RefreshTags();
                }
                else
                {
                    Interlocked.CompareExchange(ref _updateTags, oldUpdateTags, -1);
                }
            }

            if (refreshCommits)
                _repo.RefreshCommits();

            var oldUpdateIgnoredDirs = Interlocked.Exchange(ref _updateIgnoredDirs, -1);
            if (oldUpdateIgnoredDirs > 0)
            {
                if (now > oldUpdateIgnoredDirs)
                    RefreshIgnoredDirs();
                else
                    Interlocked.CompareExchange(ref _updateIgnoredDirs, oldUpdateIgnoredDirs, -1);
            }
        }

        private void CheckDirtyStateWhileInactive()
        {
            // Pending refreshes are kept as-is so they run once the repository becomes active again. Only update
            // the dirty indicator of the tab, once per batch of changes.
            var pending = Math.Max(Interlocked.Read(ref _updateWC), Interlocked.Read(ref _updateBranch));
            if (pending <= 0 || pending == _lastDirtyStateCheck || DateTime.Now.ToFileTime() <= pending)
                return;

            _lastDirtyStateCheck = pending;
            _repo.RefreshDirtyState();
        }

        private void OnRepositoryChanged(object o, FileSystemEventArgs e)
        {
            try
            {
                if (string.IsNullOrEmpty(e.Name) || e.Name.Equals(".git", StringComparison.Ordinal))
                    return;

                var name = e.Name.Replace('\\', '/').TrimEnd('/');
                if (name.EndsWith("/.git", StringComparison.Ordinal))
                {
                    _submoduleDirs.Clear();
                    return;
                }

                if (name.StartsWith(".git/", StringComparison.Ordinal))
                    HandleGitDirFileChanged(name.Substring(5));
                else
                    HandleWorkingCopyFileChanged(name, e.FullPath, e.ChangeType);
            }
            catch
            {
                // Never let an exception escape on the FileSystemWatcher thread.
            }
        }

        /// <summary>
        ///     The internal buffer overflowed (a large fetch or checkout writes thousands of files), so
        ///     some events were dropped and we cannot know which. Reload everything once things settle.
        /// </summary>
        private void OnWatcherError(object o, ErrorEventArgs e)
        {
            // Try to re-arm the watcher. On Windows the underlying directory handle can be
            // lost (directory renamed/recreated, removable drive hiccup), after which the
            // watcher stops raising events permanently.
            if (o is FileSystemWatcher watcher)
            {
                try
                {
                    watcher.EnableRaisingEvents = false;
                    watcher.EnableRaisingEvents = true;
                }
                catch
                {
                    // The watcher may be disposed or the path permanently gone.
                }
            }

            var desired = DateTime.Now.AddSeconds(1).ToFileTime();
            Interlocked.Exchange(ref _updateBranch, desired);
            Interlocked.Exchange(ref _updateTags, desired);
            Interlocked.Exchange(ref _updateStashes, desired);
            Interlocked.Exchange(ref _updateWC, desired);
            if (_repo.MayHaveSubmodules())
                Interlocked.Exchange(ref _updateSubmodules, desired);

            // Tell the user why everything is reloaded, but only for changes made outside of SourceGit
            // (no locked operation is running) and at most once every 10 seconds.
            var now = DateTime.Now.ToFileTime();
            var noticeTime = Interlocked.Read(ref _overflowNoticeTime);
            if (Interlocked.Read(ref _lockCount) == 0 && now > noticeTime &&
                Interlocked.CompareExchange(ref _overflowNoticeTime, DateTime.Now.AddSeconds(10).ToFileTime(), noticeTime) == noticeTime)
                _repo.NotifyReloadedByExternalChanges();
        }

        private void OnGitDirChanged(object o, FileSystemEventArgs e)
        {
            try
            {
                if (string.IsNullOrEmpty(e.Name))
                    return;

                var name = e.Name.Replace('\\', '/').TrimEnd('/');
                HandleGitDirFileChanged(name);
            }
            catch
            {
                // Never let an exception escape on the FileSystemWatcher thread.
            }
        }

        private void OnWorkingCopyChanged(object o, FileSystemEventArgs e)
        {
            try
            {
                if (string.IsNullOrEmpty(e.Name))
                    return;

                var name = e.Name.Replace('\\', '/').TrimEnd('/');
                if (name.Equals(".git", StringComparison.Ordinal) ||
                    name.StartsWith(".git/", StringComparison.Ordinal))
                    return;

                if (name.EndsWith("/.git", StringComparison.Ordinal))
                {
                    _submoduleDirs.Clear();
                    return;
                }

                HandleWorkingCopyFileChanged(name, e.FullPath, e.ChangeType);
            }
            catch
            {
                // Never let an exception escape on the FileSystemWatcher thread.
            }
        }

        private void HandleGitDirFileChanged(string name)
        {
            if (name.Contains("fsmonitor--daemon/", StringComparison.Ordinal) ||
                name.EndsWith(".lock", StringComparison.Ordinal) ||
                name.StartsWith("lfs/", StringComparison.Ordinal))
                return;

            if (name.StartsWith("modules", StringComparison.Ordinal))
            {
                if (name.EndsWith("/HEAD", StringComparison.Ordinal) ||
                    name.EndsWith("/ORIG_HEAD", StringComparison.Ordinal))
                {
                    var desired = DateTime.Now.AddSeconds(1).ToFileTime();
                    Interlocked.Exchange(ref _updateSubmodules, desired);
                    Interlocked.Exchange(ref _updateWC, desired);
                }
            }
            else if (name.Equals("MERGE_HEAD", StringComparison.Ordinal) ||
                name.Equals("AUTO_MERGE", StringComparison.Ordinal))
            {
                if (_repo.MayHaveSubmodules())
                    Interlocked.Exchange(ref _updateSubmodules, DateTime.Now.AddSeconds(1).ToFileTime());
            }
            else if (name.StartsWith("refs/tags", StringComparison.Ordinal))
            {
                Interlocked.Exchange(ref _updateTags, DateTime.Now.AddSeconds(.5).ToFileTime());
            }
            else if (name.StartsWith("refs/stash", StringComparison.Ordinal) || name.Equals("logs/refs/stash", StringComparison.Ordinal))
            {
                Interlocked.Exchange(ref _updateStashes, DateTime.Now.AddSeconds(.5).ToFileTime());
            }
            else if (name.Equals("HEAD", StringComparison.Ordinal) ||
                name.Equals("BISECT_START", StringComparison.Ordinal) ||
                name.StartsWith("refs/heads/", StringComparison.Ordinal) ||
                name.StartsWith("refs/remotes/", StringComparison.Ordinal) ||
                (name.StartsWith("worktrees/", StringComparison.Ordinal) && name.EndsWith("/HEAD", StringComparison.Ordinal)))
            {
                Interlocked.Exchange(ref _updateBranch, DateTime.Now.AddSeconds(.5).ToFileTime());
            }
            else if (name.Equals("packed-refs", StringComparison.Ordinal))
            {
                var desired = DateTime.Now.AddSeconds(.5).ToFileTime();
                Interlocked.Exchange(ref _updateBranch, desired);
                Interlocked.Exchange(ref _updateTags, desired);
            }
            else if (name.StartsWith("reftable/", StringComparison.Ordinal))
            {
                var desired = DateTime.Now.AddSeconds(.5).ToFileTime();
                Interlocked.Exchange(ref _updateBranch, desired);
                Interlocked.Exchange(ref _updateTags, desired);
                Interlocked.Exchange(ref _updateStashes, desired);
            }
            else if (name.Equals("index", StringComparison.Ordinal) || name.Equals("info/exclude", StringComparison.Ordinal))
            {
                // Tracked files or ignore rules may have changed, so the known ignored directories are not reliable anymore.
                InvalidateIgnoredDirs();
                Interlocked.Exchange(ref _updateWC, DateTime.Now.AddSeconds(1).ToFileTime());
            }
            else if (name.StartsWith("objects/", StringComparison.Ordinal))
            {
                Interlocked.Exchange(ref _updateWC, DateTime.Now.AddSeconds(1).ToFileTime());
            }
            else if (name.StartsWith("worktrees/", StringComparison.Ordinal) && name.EndsWith("/index", StringComparison.Ordinal))
            {
                InvalidateIgnoredDirs();
            }
        }

        private void HandleWorkingCopyFileChanged(string name, string fullpath, WatcherChangeTypes changeType)
        {
            if (name.StartsWith(".vs/", StringComparison.Ordinal))
                return;

            if (name.Equals(".gitmodules", StringComparison.Ordinal))
            {
                _submoduleDirs.Clear();

                var desired = DateTime.Now.AddSeconds(1).ToFileTime();
                Interlocked.Exchange(ref _updateSubmodules, desired);
                Interlocked.Exchange(ref _updateWC, desired);
                return;
            }

            if (IsInIgnoredDir(name))
                return;

            if (name.Equals(".gitignore", StringComparison.Ordinal) || name.EndsWith("/.gitignore", StringComparison.Ordinal))
                InvalidateIgnoredDirs();

            // A new directory may be an ignored one (the output folder of the first build, for example).
            var isDir = Directory.Exists(fullpath);
            if (isDir && changeType is WatcherChangeTypes.Created or WatcherChangeTypes.Renamed)
                Interlocked.Exchange(ref _updateIgnoredDirs, DateTime.Now.AddSeconds(1).ToFileTime());

            var dir = isDir ? fullpath : Path.GetDirectoryName(fullpath);
            if (IsInSubmodule(dir))
            {
                Interlocked.Exchange(ref _updateSubmodules, DateTime.Now.AddSeconds(1).ToFileTime());
                return;
            }

            Interlocked.Exchange(ref _updateWC, DateTime.Now.AddSeconds(1).ToFileTime());
        }

        private bool IsInSubmodule(string folder)
        {
            if (string.IsNullOrEmpty(folder) || folder.Equals(_root, StringComparison.Ordinal))
                return false;

            if (_submoduleDirs.TryGetValue(folder, out var cached))
                return cached;

            var isInSubmodule = File.Exists($"{folder}/.git") || IsInSubmodule(Path.GetDirectoryName(folder));
            _submoduleDirs.TryAdd(folder, isInSubmodule);
            return isInSubmodule;
        }

        /// <summary>
        ///     Changes inside a directory that git ignores entirely (for example the output folders of a build) can
        ///     never change the result of `git status`, so there is no need to refresh the working copy for them.
        ///     The ignored directories are queried lazily, and queried again after ignore rules or the index change.
        /// </summary>
        private bool IsInIgnoredDir(string name)
        {
            var ignoredDirs = _ignoredDirs;
            if (ignoredDirs == null)
            {
                // Do NOT postpone a pending query, so that it still runs while files are written continuously.
                if (Interlocked.Read(ref _updateIgnoredDirs) <= 0)
                    Interlocked.Exchange(ref _updateIgnoredDirs, DateTime.Now.AddSeconds(.5).ToFileTime());

                return false;
            }

            if (ignoredDirs.Count == 0)
                return false;

            if (ignoredDirs.Contains($"{name}/"))
                return true;

            var idx = name.IndexOf('/');
            while (idx > 0)
            {
                if (ignoredDirs.Contains(name.Substring(0, idx + 1)))
                    return true;

                idx = name.IndexOf('/', idx + 1);
            }

            return false;
        }

        private void InvalidateIgnoredDirs()
        {
            lock (_ignoredDirsLock)
            {
                _ignoredDirsVersion++;
                _ignoredDirs = null;
            }
        }

        private void RefreshIgnoredDirs()
        {
            long version;
            lock (_ignoredDirsLock)
                version = _ignoredDirsVersion;

            Task.Run(async () =>
            {
                var ignoredDirs = await new Commands.QueryIgnoredDirectories(_root).GetResultAsync().ConfigureAwait(false);
                lock (_ignoredDirsLock)
                {
                    // Drop the result if ignore rules or the index have changed in the meantime.
                    if (_ignoredDirsVersion == version)
                        _ignoredDirs = ignoredDirs;
                }
            });
        }

        private readonly IRepository _repo;
        private readonly string _root;
        private List<FileSystemWatcher> _watchers;
        private Timer _timer;
        private volatile bool _isActive = true;
        private long _lastDirtyStateCheck = 0;

        private long _lockCount;
        private long _updateWC;
        private long _updateBranch;
        private long _updateSubmodules;
        private long _updateStashes;
        private long _updateTags;
        private long _updateIgnoredDirs;

        private readonly ConcurrentDictionary<string, bool> _submoduleDirs = new();
        private readonly Lock _ignoredDirsLock = new();
        private volatile HashSet<string> _ignoredDirs = null;
        private long _ignoredDirsVersion;
        private long _overflowNoticeTime;
    }
}
