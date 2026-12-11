using System.IO;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SourceGit.ViewModels
{
    /// <summary>
    ///     Commit details are loaded in the background, the properties start with placeholders built from the SHA
    ///     only. Contexts are reused across working-copy refreshes while their <see cref="Key"/> does not change.
    /// </summary>
    public abstract class InProgressContext : ObservableObject
    {
        public string Name
        {
            get;
            protected set;
        }

        public string Key
        {
            get;
            set;
        }

        public Task Loaded
        {
            get;
            protected set;
        } = Task.CompletedTask;

        public async Task ContinueAsync(CommandLog log)
        {
            if (_continueCmd != null)
                await _continueCmd.Use(log).ExecAsync();
        }

        public async Task SkipAsync(CommandLog log)
        {
            if (_skipCmd != null)
                await _skipCmd.Use(log).ExecAsync();
        }

        public async Task AbortAsync(CommandLog log)
        {
            if (_abortCmd != null)
                await _abortCmd.Use(log).ExecAsync();

            OnAborted();
        }

        protected virtual void OnAborted()
        {
        }

        protected static Task<Models.Commit> QueryCommitAsync(string repo, string sha)
        {
            return Task.Run(() => new Commands.QuerySingleCommit(repo, sha).GetResultAsync());
        }

        protected Commands.Command _continueCmd = null;
        protected Commands.Command _skipCmd = null;
        protected Commands.Command _abortCmd = null;
    }

    public class CherryPickInProgress : InProgressContext
    {
        public Models.Commit Head
        {
            get => _head;
            private set => SetProperty(ref _head, value);
        }

        public string HeadName
        {
            get => _headName;
            private set => SetProperty(ref _headName, value);
        }

        public CherryPickInProgress(Repository repo, string headSHA)
        {
            Name = "Cherry-Pick";

            _continueCmd = new Commands.Command
            {
                WorkingDirectory = repo.FullPath,
                Context = repo.FullPath,
                Args = "cherry-pick --continue",
            };

            _skipCmd = new Commands.Command
            {
                WorkingDirectory = repo.FullPath,
                Context = repo.FullPath,
                Args = "cherry-pick --skip",
            };

            _abortCmd = new Commands.Command
            {
                WorkingDirectory = repo.FullPath,
                Context = repo.FullPath,
                Args = "cherry-pick --abort",
            };

            Head = new Models.Commit() { SHA = headSHA };
            HeadName = Head.GetFriendlyName();
            Loaded = LoadAsync(repo.FullPath, headSHA);
        }

        private async Task LoadAsync(string repo, string headSHA)
        {
            var head = await QueryCommitAsync(repo, headSHA);
            if (head == null)
                return;

            Head = head;
            HeadName = head.GetFriendlyName();
        }

        private Models.Commit _head = null;
        private string _headName = string.Empty;
    }

    public class RebaseInProgress : InProgressContext
    {
        public string HeadName
        {
            get;
        }

        public string BaseName
        {
            get => _baseName;
            private set => SetProperty(ref _baseName, value);
        }

        public Models.Commit StoppedAt
        {
            get => _stoppedAt;
            private set => SetProperty(ref _stoppedAt, value);
        }

        public Models.Commit Onto
        {
            get => _onto;
            private set => SetProperty(ref _onto, value);
        }

        /// <param name="stoppedSHA">Content of `rebase-merge/stopped-sha`, or null when that file does not exist.</param>
        public RebaseInProgress(Repository repo, string headName, string stoppedSHA, string ontoSHA)
        {
            _gitDir = repo.GitDir;
            Name = "Rebase";

            _continueCmd = new Commands.Command
            {
                WorkingDirectory = repo.FullPath,
                Context = repo.FullPath,
                Editor = Commands.Command.EditorType.RebaseEditor,
                Args = "rebase --continue",
            };

            _skipCmd = new Commands.Command
            {
                WorkingDirectory = repo.FullPath,
                Context = repo.FullPath,
                Args = "rebase --skip",
            };

            _abortCmd = new Commands.Command
            {
                WorkingDirectory = repo.FullPath,
                Context = repo.FullPath,
                Args = "rebase --abort",
                RaiseError = false,
            };

            HeadName = headName ?? string.Empty;
            if (HeadName.StartsWith("refs/heads/"))
                HeadName = HeadName.Substring(11);
            else if (HeadName.StartsWith("refs/tags/"))
                HeadName = HeadName.Substring(10);

            if (!string.IsNullOrEmpty(stoppedSHA))
                StoppedAt = new Models.Commit() { SHA = stoppedSHA };

            if (!string.IsNullOrEmpty(ontoSHA))
            {
                Onto = new Models.Commit() { SHA = ontoSHA };
                BaseName = Onto.GetFriendlyName();
            }

            Loaded = LoadAsync(repo.FullPath, stoppedSHA, ontoSHA);
        }

        protected override void OnAborted()
        {
            var rebaseMergeDir = Path.Combine(_gitDir, "rebase-merge");
            Models.RepoFS.DeleteDirectory(rebaseMergeDir);

            var rebaseApplyDir = Path.Combine(_gitDir, "rebase-apply");
            Models.RepoFS.DeleteDirectory(rebaseApplyDir);

            var jobFile = Path.Combine(_gitDir, "sourcegit.interactive_rebase");
            Models.RepoFS.DeleteFile(jobFile);
        }

        private async Task LoadAsync(string repo, string stoppedSHA, string ontoSHA)
        {
            if (stoppedSHA == null)
            {
                var headName = HeadName;
                stoppedSHA = await Task.Run(() => new Commands.QueryRevisionByRefName(repo, headName).GetResultAsync());
            }

            if (!string.IsNullOrEmpty(stoppedSHA))
            {
                var stoppedAt = await QueryCommitAsync(repo, stoppedSHA);
                StoppedAt = stoppedAt ?? new Models.Commit() { SHA = stoppedSHA };
            }

            if (string.IsNullOrEmpty(ontoSHA))
                return;

            var onto = await QueryCommitAsync(repo, ontoSHA);
            if (onto != null)
            {
                Onto = onto;
                BaseName = onto.GetFriendlyName();
            }
        }

        private readonly string _gitDir;
        private string _baseName = string.Empty;
        private Models.Commit _stoppedAt = null;
        private Models.Commit _onto = null;
    }

    public class RevertInProgress : InProgressContext
    {
        public Models.Commit Head
        {
            get => _head;
            private set => SetProperty(ref _head, value);
        }

        public RevertInProgress(Repository repo, string headSHA)
        {
            Name = "Revert";

            _continueCmd = new Commands.Command
            {
                WorkingDirectory = repo.FullPath,
                Context = repo.FullPath,
                Args = "revert --continue",
            };

            _skipCmd = new Commands.Command
            {
                WorkingDirectory = repo.FullPath,
                Context = repo.FullPath,
                Args = "revert --skip",
            };

            _abortCmd = new Commands.Command
            {
                WorkingDirectory = repo.FullPath,
                Context = repo.FullPath,
                Args = "revert --abort",
            };

            Head = new Models.Commit() { SHA = headSHA };
            Loaded = LoadAsync(repo.FullPath, headSHA);
        }

        private async Task LoadAsync(string repo, string headSHA)
        {
            var head = await QueryCommitAsync(repo, headSHA);
            if (head != null)
                Head = head;
        }

        private Models.Commit _head = null;
    }

    public class MergeInProgress : InProgressContext
    {
        public string Current
        {
            get => _current;
            private set => SetProperty(ref _current, value);
        }

        public Models.Commit Source
        {
            get => _source;
            private set => SetProperty(ref _source, value);
        }

        public string SourceName
        {
            get => _sourceName;
            private set => SetProperty(ref _sourceName, value);
        }

        public MergeInProgress(Repository repo, string sourceSHA)
        {
            Name = "Merge";

            _continueCmd = new Commands.Command
            {
                WorkingDirectory = repo.FullPath,
                Context = repo.FullPath,
                Args = "merge --continue",
            };

            _abortCmd = new Commands.Command
            {
                WorkingDirectory = repo.FullPath,
                Context = repo.FullPath,
                Args = "merge --abort",
            };

            Source = new Models.Commit() { SHA = sourceSHA };
            SourceName = Source.GetFriendlyName();
            Loaded = LoadAsync(repo.FullPath, sourceSHA);
        }

        private async Task LoadAsync(string repo, string sourceSHA)
        {
            Current = await Task.Run(() => new Commands.QueryCurrentBranch(repo).GetResultAsync());

            var source = await QueryCommitAsync(repo, sourceSHA);
            if (source == null)
                return;

            Source = source;
            SourceName = source.GetFriendlyName();
        }

        private string _current = string.Empty;
        private Models.Commit _source = null;
        private string _sourceName = string.Empty;
    }
}
