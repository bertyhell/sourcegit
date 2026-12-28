using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Threading;

namespace SourceGit.ViewModels
{
    public enum MergeTestingState
    {
        Disabled = 0,
        Testing,
        WillCauseConflicts,
        UnknownError,
        NoConflicts,
        CanFastForward,
    }

    public class Merge : Popup
    {
        public object Source
        {
            get;
        }

        public string Into
        {
            get;
        }

        public Models.MergeMode Mode
        {
            get => _mode;
            set
            {
                if (SetProperty(ref _mode, value))
                    CanEditMessage = _mode == Models.MergeMode.Default || _mode == Models.MergeMode.NoFastForward;
            }
        }

        public bool CanEditMessage
        {
            get => _canEditMessage;
            set => SetProperty(ref _canEditMessage, value);
        }

        public bool Edit
        {
            get;
            set;
        } = false;

        public bool CheckoutIntoFirst
        {
            get => (_checkoutFirst != null && !_checkoutFirst.IsCurrent) || _fastForwardLocal || (_remoteInto != null && _checkoutFirst == null);
        }

        public MergeTestingState TestingState
        {
            get => _testingState;
            private set => SetProperty(ref _testingState, value);
        }

        public Merge(Repository repo, Models.Branch source, string into, bool forceFastForward)
        {
            _repo = repo;
            _sourceName = source.FriendlyName;

            Source = source;
            Into = into;
            Mode = forceFastForward ? Models.MergeMode.FastForward : AutoSelectMergeMode();

            if (!forceFastForward)
                Test();
        }

        /// <summary>
        ///     Merges `source` into `into`, which does not have to be the current branch. A local `into` is checked out
        ///     first. For a remote `into`, the local branch tracking it is checked out (and fast-forwarded when it is only
        ///     behind), or created when there is none.
        /// </summary>
        public Merge(Repository repo, Models.Branch source, Models.Branch into)
        {
            _repo = repo;
            _sourceName = source.FriendlyName;
            Source = source;

            var testInto = into.Name;
            if (into.IsLocal)
            {
                Into = into.Name;
                if (!into.IsCurrent)
                    _checkoutFirst = into;
            }
            else
            {
                _remoteInto = into;

                var local = FindLocalTrackingBranch(repo, into);
                if (local == null)
                {
                    Into = into.Name;
                    testInto = into.FullName;
                }
                else
                {
                    Into = local.Name;
                    _checkoutFirst = local;

                    // Only fast-forward to the remote branch when that cannot lose local commits.
                    _fastForwardLocal = local.Ahead.Count == 0 && !local.Head.Equals(into.Head, StringComparison.Ordinal);
                    testInto = _fastForwardLocal ? into.FullName : local.Name;
                }
            }

            Mode = AutoSelectMergeMode();
            Test(testInto);
        }

        /// <summary>
        ///     Whether `into` can be checked out (or, for a remote branch, its local tracking branch checked out or created)
        ///     to merge into it.
        /// </summary>
        public static bool CanMergeInto(Repository repo, Models.Branch into)
        {
            if (into.IsCurrent)
                return true;

            if (into.IsLocal)
                return !into.HasWorktree;

            var local = FindLocalTrackingBranch(repo, into);
            if (local != null)
                return !local.HasWorktree;

            // A local branch with the same name that does not track `into` blocks creating the tracking branch.
            return !repo.Branches.Exists(x => x.IsLocal && x.Name.Equals(into.Name, StringComparison.Ordinal));
        }

        private static Models.Branch FindLocalTrackingBranch(Repository repo, Models.Branch remote)
        {
            return repo.Branches.Find(x => x.IsLocal && remote.FullName.Equals(x.Upstream, StringComparison.Ordinal));
        }

        public Merge(Repository repo, Models.Commit source, string into)
        {
            _repo = repo;
            _sourceName = source.SHA;

            Source = source;
            Into = into;
            Mode = AutoSelectMergeMode();

            Test();
        }

        public Merge(Repository repo, Models.Tag source, string into)
        {
            _repo = repo;
            _sourceName = source.Name;

            Source = source;
            Into = into;
            Mode = AutoSelectMergeMode();

            Test();
        }

        public override async Task<bool> Sure()
        {
            using var lockWatcher = _repo.LockWatcher();
            _repo.ClearCommitMessage();
            ProgressDescription = $"Merging '{_sourceName}' into '{Into}' ...";

            var log = _repo.CreateLog($"Merging '{_sourceName}' into '{Into}'");
            Use(log);

            if (CheckoutIntoFirst)
            {
                ProgressDescription = $"Checkout '{Into}' ...";

                bool checkedOut;
                if (_remoteInto != null && _checkoutFirst == null)
                {
                    // Create a local branch tracking the remote branch.
                    checkedOut = await new Commands.Checkout(_repo.FullPath)
                        .Use(log)
                        .BranchAsync(Into, _remoteInto.FullName, false, false);

                    if (checkedOut)
                    {
                        await new Commands.Branch(_repo.FullPath, Into)
                            .Use(log)
                            .SetUpstreamAsync(_remoteInto);

                        await _repo.AutoUpdateSubmodulesAsync(log);
                        _repo.RefreshAfterCreateBranch(new Models.Branch()
                        {
                            Name = Into,
                            FullName = $"refs/heads/{Into}",
                            CommitterDate = _remoteInto.CommitterDate,
                            Head = _remoteInto.Head,
                            IsLocal = true,
                            Upstream = _remoteInto.FullName,
                        }, true);
                    }
                }
                else if (_fastForwardLocal)
                {
                    checkedOut = await new Commands.Checkout(_repo.FullPath)
                        .Use(log)
                        .BranchAsync(Into, _remoteInto.FullName, false, true);

                    if (checkedOut)
                    {
                        await _repo.AutoUpdateSubmodulesAsync(log);

                        _checkoutFirst.Behind.Clear();
                        _checkoutFirst.Head = _remoteInto.Head;
                        _checkoutFirst.CommitterDate = _remoteInto.CommitterDate;
                        _repo.RefreshAfterCheckoutBranch(_checkoutFirst);
                    }
                }
                else
                {
                    checkedOut = await new Commands.Checkout(_repo.FullPath)
                        .Use(log)
                        .BranchAsync(Into, false);

                    if (checkedOut)
                    {
                        await _repo.AutoUpdateSubmodulesAsync(log);
                        _repo.RefreshAfterCheckoutBranch(_checkoutFirst);
                    }
                }

                if (!checkedOut)
                {
                    _repo.MarkWorkingCopyDirtyManually();
                    log.Complete();
                    return false;
                }

                ProgressDescription = $"Merging '{_sourceName}' into '{Into}' ...";
            }

            var succ = await new Commands.Merge(_repo.FullPath, _sourceName, Mode.Arg, _canEditMessage && Edit)
                .Use(log)
                .ExecAsync();

            if (succ)
            {
                var squashMsgFile = Path.Combine(_repo.GitDir, "SQUASH_MSG");
                if (Mode == Models.MergeMode.Squash && File.Exists(squashMsgFile))
                {
                    var msg = await File.ReadAllTextAsync(squashMsgFile);
                    _repo.SetCommitMessage(msg);
                }

                await _repo.AutoUpdateSubmodulesAsync(log);
            }

            log.Complete();

            if (succ && _repo.SelectedViewIndex == 0)
            {
                var head = await new Commands.QueryRevisionByRefName(_repo.FullPath, "HEAD").GetResultAsync();
                _repo.NavigateToCommit(head, true);
            }

            return true;
        }

        private Models.MergeMode AutoSelectMergeMode()
        {
            var config = new Commands.Config(_repo.FullPath).Get($"branch.{Into}.mergeoptions");
            var mode = config switch
            {
                "--ff-only" => Models.MergeMode.FastForward,
                "--no-ff" => Models.MergeMode.NoFastForward,
                "--squash" => Models.MergeMode.Squash,
                "--no-commit" or "--no-ff --no-commit" => Models.MergeMode.DontCommit,
                _ => null,
            };

            if (mode != null)
                return mode;

            var preferredMergeModeIdx = _repo.Settings.PreferredMergeMode;
            if (preferredMergeModeIdx < 0 || preferredMergeModeIdx > Models.MergeMode.Supported.Length)
                return Models.MergeMode.Default;

            return Models.MergeMode.Supported[preferredMergeModeIdx];
        }

        private void Test(string into = null)
        {
            var canTestMerge = Native.OS.GitVersion >= Models.GitVersions.TESTING_MERGE;
            var canAutoSelectFastForward = Mode == Models.MergeMode.Default;
            if (!canTestMerge && !canAutoSelectFastForward)
                return;

            TestingState = MergeTestingState.Testing;
            into ??= Into;

            Task.Run(async () =>
            {
                // `into` is an ancestor of the source: the merge is a fast-forward, which can never conflict.
                var canFastForward = await new Commands.IsAncestor(_repo.FullPath, into, _sourceName)
                    .GetResultAsync()
                    .ConfigureAwait(false);

                if (canFastForward)
                {
                    var selectFastForward = canAutoSelectFastForward && !await IsFastForwardOverriddenAsync().ConfigureAwait(false);

                    Dispatcher.UIThread.Post(() =>
                    {
                        // Leave the mode alone if the user picked another one while testing.
                        if (selectFastForward && Mode == Models.MergeMode.Default)
                            Mode = Models.MergeMode.FastForward;

                        TestingState = MergeTestingState.CanFastForward;
                    });
                    return;
                }

                if (!canTestMerge)
                {
                    Dispatcher.UIThread.Post(() => TestingState = MergeTestingState.Disabled);
                    return;
                }

                var exitCode = await new Commands.MergeTree(_repo.FullPath, _sourceName, into)
                    .GetExitCodeAsync()
                    .ConfigureAwait(false);

                Dispatcher.UIThread.Post(() => TestingState = exitCode switch
                {
                    0 => MergeTestingState.NoConflicts,
                    1 => MergeTestingState.WillCauseConflicts,
                    _ => MergeTestingState.UnknownError,
                });
            });
        }

        /// <summary>
        ///     Whether git may be configured to not fast-forward by default, so that "Default" must be kept.
        /// </summary>
        private async Task<bool> IsFastForwardOverriddenAsync()
        {
            var config = new Commands.Config(_repo.FullPath);
            var mergeFF = await config.GetAsync("merge.ff").ConfigureAwait(false);
            if (mergeFF?.Trim().ToLowerInvariant() is "false" or "no" or "off" or "0")
                return true;

            // Options that match a merge mode have been selected already. Leave any other combination to git.
            var mergeOptions = await config.GetAsync($"branch.{Into}.mergeoptions").ConfigureAwait(false);
            return !string.IsNullOrWhiteSpace(mergeOptions);
        }

        private readonly Repository _repo = null;
        private readonly string _sourceName;
        private readonly Models.Branch _checkoutFirst = null;
        private readonly Models.Branch _remoteInto = null;
        private readonly bool _fastForwardLocal = false;
        private Models.MergeMode _mode = Models.MergeMode.Default;
        private bool _canEditMessage = true;
        private MergeTestingState _testingState = MergeTestingState.Disabled;
    }
}
