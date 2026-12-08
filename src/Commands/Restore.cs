namespace SourceGit.Commands
{
    public class Restore : Command
    {
        public Restore(string repo, string pathspecFile, bool includeStaged = false)
        {
            WorkingDirectory = repo;
            Context = repo;
            Args = includeStaged
                ? $"restore --progress --source=HEAD --staged --worktree --recurse-submodules --pathspec-from-file={pathspecFile.Quoted()}"
                : $"restore --progress --worktree --recurse-submodules --pathspec-from-file={pathspecFile.Quoted()}";
        }
    }
}
