using System.ComponentModel;
using Cshubben.Core.Features.Claude;
using Cshubben.Core.Features.Errors;
using Cshubben.Core.Features.Settings;

namespace Cshubben.Services;

/// <summary>
/// The code of a deployed commit checked out into a separate worktree in the temp folder, for one analysis. The user's own clone is only
/// asked to add a worktree (git never moves its branch or working tree for that) and is asked to remove it afterwards; nothing in it changes.
/// </summary>
sealed class CodeCheckout : IDisposable
{
    private static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(120);
    private readonly IProcessRunner _git;
    private readonly string _clone;
    private bool _disposed;

    private CodeCheckout(IProcessRunner git, string clone, string folder, string sha)
    {
        _git = git;
        _clone = clone;
        Folder = folder;
        Sha = sha;
    }

    /// <summary>The folder Claude reads (the root of the repository at <see cref="Sha"/>).</summary>
    public string Folder { get; }

    public string Sha { get; }

    /// <summary>True when a local clone of the repository is where the settings say clones are, so the deeper analysis can be offered.</summary>
    public static bool Available(string clonesFolder, string? repo) => FindClone(clonesFolder, repo) is not null;

    private static string? FindClone(string clonesFolder, string? repo) =>
        CodeWorktree.FindClone(clonesFolder, repo, folder => Directory.Exists(Path.Combine(folder, ".git")) || File.Exists(Path.Combine(folder, ".git")));

    /// <summary>
    /// Checks the commit out; a <see cref="CodeCheckoutException"/> says why when it could not (in words for the panel). When the clone does not
    /// have the commit, it is fetched by id, then through <paramref name="pullRef"/> (a pull request head, for a pull request from a fork).
    /// </summary>
    public static async Task<CodeCheckout> OpenAsync(
        string clonesFolder, string repo, string? sha, Action<string> setStage, CancellationToken cancellationToken, string? pullRef = null, IProcessRunner? git = null)
    {
        git ??= new ProcessRunner();
        if (!CodeWorktree.IsCommit(sha)) throw new CodeCheckoutException("The commit is not known, so its code cannot be checked out.");
        var clone = FindClone(clonesFolder, repo)
            ?? throw new CodeCheckoutException("No local clone of " + repo + " was found under " + (string.IsNullOrWhiteSpace(clonesFolder) ? "(no folder set; see Settings, Data)" : clonesFolder) + ".");

        var folder = CodeWorktree.CheckoutFolder(Path.GetTempPath(), repo, sha!, Guid.NewGuid());
        Directory.CreateDirectory(Path.GetDirectoryName(folder)!);
        setStage("Checking out " + sha![..Math.Min(7, sha.Length)] + " of " + repo + "…");

        var added = await RunGitAsync(git, CodeWorktree.AddArgs(clone, folder, sha), cancellationToken).ConfigureAwait(false);
        if (added.ExitCode != 0)
        {
            // The clone may not have that commit yet (deployed from a branch it has not fetched): fetch just that commit and try once more.
            setStage("Fetching " + sha[..Math.Min(7, sha.Length)] + " into the clone…");
            var fetched = await RunGitAsync(git, CodeWorktree.FetchArgs(clone, sha), cancellationToken).ConfigureAwait(false);
            if (fetched.ExitCode != 0 && pullRef is not null)
                fetched = await RunGitAsync(git, CodeWorktree.FetchRefArgs(clone, pullRef), cancellationToken).ConfigureAwait(false);
            if (fetched.ExitCode != 0) throw new CodeCheckoutException("git could not get the commit: " + FirstLine(fetched.StdErr));
            added = await RunGitAsync(git, CodeWorktree.AddArgs(clone, folder, sha), cancellationToken).ConfigureAwait(false);
            if (added.ExitCode != 0) throw new CodeCheckoutException("git could not check the commit out: " + FirstLine(added.StdErr));
        }

        return new CodeCheckout(git, clone, folder, sha);
    }

    private static async Task<ProcessResult> RunGitAsync(IProcessRunner git, IReadOnlyList<string> args, CancellationToken cancellationToken)
    {
        try
        {
            var result = await git.RunAsync(new ProcessRequest("git", args, null, null, GitTimeout), cancellationToken).ConfigureAwait(false);
            return result.TimedOut ? new ProcessResult(-1, "", "git took too long.") : result;
        }
        catch (Win32Exception)
        {
            throw new CodeCheckoutException("git could not be started. Install Git for Windows and make sure it is on the PATH.");
        }
    }

    private static string FirstLine(string text)
    {
        var line = text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "no details were given";
        return line.Length <= 240 ? line : line[..240] + "…";
    }

    /// <summary>Removes the worktree again (git first, then the folder if git left anything). Never throws.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            _git.RunAsync(new ProcessRequest("git", CodeWorktree.RemoveArgs(_clone, Folder), null, null, GitTimeout)).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            // The folder is removed below; a stale worktree entry in the clone is cleaned by `git worktree prune` later.
        }

        try
        {
            if (Directory.Exists(Folder)) Directory.Delete(Folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Temp folder: Windows clears it eventually.
        }
    }
}

/// <summary>Why a checkout could not be made, in words for the Errors panel.</summary>
sealed class CodeCheckoutException : Exception
{
    public CodeCheckoutException(string message) : base(message)
    {
    }
}
