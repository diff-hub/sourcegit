using System.IO;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SourceGit.ViewModels
{
    public class Conflict : ObservableObject
    {
        public string Marker
        {
            get => _change.ConflictMarker;
        }

        public string Description
        {
            get => _change.ConflictDesc;
        }

        public object Theirs
        {
            get => _theirs;
            private set => SetProperty(ref _theirs, value);
        }

        public object Mine
        {
            get => _mine;
            private set => SetProperty(ref _mine, value);
        }

        public bool IsResolved
        {
            get => _isResolved;
            private set => SetProperty(ref _isResolved, value);
        }

        public bool CanMerge
        {
            get => _canMerge;
            private set => SetProperty(ref _canMerge, value);
        }

        public Conflict(Repository repo, WorkingCopy wc, Models.Change change, Conflict previous = null)
        {
            _repo = repo;
            _wc = wc;
            _change = change;

            // Keep showing the last known state of the same file while it is reloaded (working-copy refresh).
            if (previous != null && previous._change.Path == change.Path && previous._change.ConflictReason == change.ConflictReason)
            {
                _head = previous._head;
                _canMerge = previous._canMerge;
                _isResolved = previous._isResolved;
                _mine = previous._mine;
                _theirs = previous._theirs;
            }

            _ = LoadAsync(wc.InProgressContext);
        }

        public async Task UseTheirsAsync()
        {
            await _wc.UseTheirsAsync([_change]);
        }

        public async Task UseMineAsync()
        {
            await _wc.UseMineAsync([_change]);
        }

        public MergeConflictEditor CreateOpenMergeEditorRequest()
        {
            return CanMerge ? new MergeConflictEditor(_repo, _head, _change.Path) : null;
        }

        public async Task MergeExternalAsync()
        {
            if (CanMerge)
                await _wc.UseExternalMergeToolAsync(_change);
        }

        private async Task LoadAsync(InProgressContext ctx)
        {
            var repoPath = _repo.FullPath;
            var change = _change;
            var headTask = Task.Run(() => new Commands.QuerySingleCommit(repoPath, "HEAD").GetResultAsync());

            var canMerge = change.ConflictReason is Models.ConflictReason.BothAdded or Models.ConflictReason.BothModified;
            if (canMerge)
                canMerge = !await Task.Run(() => Models.RepoFS.DirectoryExists(Path.Combine(repoPath, change.Path))); // Cannot merge directories (submodules)

            var isResolved = canMerge && await Task.Run(() => new Commands.IsConflictResolved(repoPath, change).GetResultAsync());
            var head = await headTask;
            if (ctx != null)
                await ctx.Loaded;

            _head = head;
            CanMerge = canMerge;
            IsResolved = isResolved;
            (Mine, Theirs) = ctx switch
            {
                CherryPickInProgress cherryPick => (_head, cherryPick.Head),
                RebaseInProgress rebase => (rebase.Onto, rebase.StoppedAt),
                RevertInProgress revert => (_head, revert.Head),
                MergeInProgress merge => (_head, merge.Source),
                _ => (_head, (object)"Stash or Patch"),
            };
        }

        private Repository _repo = null;
        private WorkingCopy _wc = null;
        private Models.Commit _head = null;
        private Models.Change _change = null;
        private object _theirs = null;
        private object _mine = null;
        private bool _isResolved = false;
        private bool _canMerge = false;
    }
}
