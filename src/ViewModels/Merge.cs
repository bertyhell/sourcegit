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

        private void Test()
        {
            var canTestMerge = Native.OS.GitVersion >= Models.GitVersions.TESTING_MERGE;
            var canAutoSelectFastForward = Mode == Models.MergeMode.Default;
            if (!canTestMerge && !canAutoSelectFastForward)
                return;

            TestingState = MergeTestingState.Testing;

            Task.Run(async () =>
            {
                // `Into` is an ancestor of the source: the merge is a fast-forward, which can never conflict.
                var canFastForward = await new Commands.IsAncestor(_repo.FullPath, Into, _sourceName)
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

                var exitCode = await new Commands.MergeTree(_repo.FullPath, _sourceName, Into)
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
        private Models.MergeMode _mode = Models.MergeMode.Default;
        private bool _canEditMessage = true;
        private MergeTestingState _testingState = MergeTestingState.Disabled;
    }
}
