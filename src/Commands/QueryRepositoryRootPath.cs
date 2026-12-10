using System.Threading.Tasks;

namespace SourceGit.Commands
{
    public class QueryRepositoryRootPath : Command
    {
        public QueryRepositoryRootPath(string path)
        {
            WorkingDirectory = path;
            Args = "rev-parse --show-toplevel";
        }

        public Result GetResult()
        {
            return ToVirtual(ReadToEnd());
        }

        public async Task<Result> GetResultAsync()
        {
            return ToVirtual(await ReadToEndAsync().ConfigureAwait(false));
        }

        private Result ToVirtual(Result rs)
        {
            if (rs.IsSuccess && Models.RemoteRepo.IsRemote(WorkingDirectory))
                rs.StdOut = Models.RemoteRepo.ToVirtual(WorkingDirectory, rs.StdOut.Trim());
            return rs;
        }
    }
}
