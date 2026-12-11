namespace SourceGit.ViewModels
{
    /// <summary>
    ///     Page content for a tab restored from a workspace that has not been opened yet. The launcher swaps it for the
    ///     real repository (or a remote placeholder) the first time the tab is activated, so restoring a workspace does
    ///     not start watchers, timers, git processes or SSH connections for tabs that are not visible.
    /// </summary>
    public class PendingRepository
    {
        public RepositoryNode Node { get; }

        public PendingRepository(RepositoryNode node)
        {
            Node = node;
        }
    }
}
