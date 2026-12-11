using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Cshubben.Core.Features.ChangeMap;

/// <summary>Reads commits, file lists, file contents and diffs from a local clone. The I/O boundary of the change map.</summary>
public interface IGitObjects
{
    /// <summary>The full id of a commit-ish (a sha or a ref), or null when the clone does not have it.</summary>
    Task<string?> ResolveAsync(string revision, CancellationToken cancellationToken = default);

    /// <summary>Gets a commit or a pull request ref from origin. False when git could not.</summary>
    Task<bool> FetchAsync(string revision, CancellationToken cancellationToken = default);

    Task<string?> MergeBaseAsync(string a, string b, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> ListFilesAsync(string sha, CancellationToken cancellationToken = default);

    /// <summary>The text of each path at <paramref name="sha"/>; paths that do not exist there are left out.</summary>
    Task<IReadOnlyDictionary<string, string>> ReadFilesAsync(string sha, IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default);

    /// <summary><c>git diff -U0 -M</c> between the two commits.</summary>
    Task<string> DiffAsync(string baseSha, string headSha, CancellationToken cancellationToken = default);
}

/// <summary>Thrown when git cannot be run or fails; the message is fit for the page.</summary>
public sealed class GitObjectsException : Exception
{
    public GitObjectsException(string message) : base(message)
    {
    }
}

/// <summary>
/// <see cref="IGitObjects"/> by running git on a clone. Reads stdout as bytes (cat-file frames by byte count). Arguments go through
/// <see cref="ProcessStartInfo.ArgumentList"/>; revisions are checked before they reach the command line.
/// </summary>
public sealed partial class GitCli : IGitObjects
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);
    private readonly string _repo;
    private readonly string _git;

    public GitCli(string repoPath, string git = "git")
    {
        _repo = repoPath;
        _git = git;
    }

    [GeneratedRegex(@"^(?:[0-9a-f]{7,64}|refs/pull/[0-9]{1,9}/head|refs/(?:heads|remotes)/[A-Za-z0-9._/-]{1,200}|origin/[A-Za-z0-9._/-]{1,200})$", RegexOptions.CultureInvariant)]
    private static partial Regex RevisionPattern();

    /// <summary>A sha or one of the ref shapes the map uses. Nothing else reaches a git command line.</summary>
    public static bool IsSafeRevision(string? revision) =>
        revision is not null && RevisionPattern().IsMatch(revision) && !revision.Contains("..", StringComparison.Ordinal);

    private static string Check(string revision) =>
        IsSafeRevision(revision) ? revision : throw new ArgumentException("Not a commit or ref the change map accepts: " + revision, nameof(revision));

    public async Task<string?> ResolveAsync(string revision, CancellationToken cancellationToken = default)
    {
        var (code, output, _) = await RunAsync(new[] { "rev-parse", "--verify", "--quiet", Check(revision) + "^{commit}" }, null, cancellationToken).ConfigureAwait(false);
        return code == 0 ? Encoding.UTF8.GetString(output).Trim() : null;
    }

    public async Task<bool> FetchAsync(string revision, CancellationToken cancellationToken = default)
    {
        var (code, _, _) = await RunAsync(new[] { "fetch", "--quiet", "origin", Check(revision) }, null, cancellationToken).ConfigureAwait(false);
        return code == 0;
    }

    public async Task<string?> MergeBaseAsync(string a, string b, CancellationToken cancellationToken = default)
    {
        var (code, output, _) = await RunAsync(new[] { "merge-base", Check(a), Check(b) }, null, cancellationToken).ConfigureAwait(false);
        return code == 0 ? Encoding.UTF8.GetString(output).Trim() : null;
    }

    public async Task<IReadOnlyList<string>> ListFilesAsync(string sha, CancellationToken cancellationToken = default)
    {
        var output = await RequireAsync(new[] { "ls-tree", "-r", "-z", "--name-only", Check(sha) }, null, cancellationToken).ConfigureAwait(false);
        return Encoding.UTF8.GetString(output).Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    public async Task<IReadOnlyDictionary<string, string>> ReadFilesAsync(string sha, IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default)
    {
        Check(sha);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var requests = paths.Where(p => !p.Contains('\n', StringComparison.Ordinal)).Select(p => sha + ":" + p).ToArray();
        if (requests.Length == 0) return result;
        var input = Encoding.UTF8.GetBytes(string.Join("\n", requests) + "\n");
        var output = await RequireAsync(new[] { "cat-file", "--batch" }, input, cancellationToken).ConfigureAwait(false);
        foreach (var blob in GitBatchReader.Parse(output, requests))
            if (blob.Text is not null) result[blob.Request[(sha.Length + 1)..]] = blob.Text;
        return result;
    }

    public async Task<string> DiffAsync(string baseSha, string headSha, CancellationToken cancellationToken = default)
    {
        var output = await RequireAsync(
            new[] { "-c", "core.quotepath=off", "diff", "--no-color", "--no-ext-diff", "-U0", "-M", Check(baseSha), Check(headSha) }, null, cancellationToken).ConfigureAwait(false);
        return Encoding.UTF8.GetString(output);
    }

    private async Task<byte[]> RequireAsync(IReadOnlyList<string> args, byte[]? input, CancellationToken cancellationToken)
    {
        var (code, output, error) = await RunAsync(args, input, cancellationToken).ConfigureAwait(false);
        if (code != 0) throw new GitObjectsException("git " + args[0] + " failed: " + FirstLine(error));
        return output;
    }

    private async Task<(int Code, byte[] Output, string Error)> RunAsync(IReadOnlyList<string> args, byte[]? input, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo
        {
            FileName = _git,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardErrorEncoding = Encoding.UTF8,
        };
        info.ArgumentList.Add("-C");
        info.ArgumentList.Add(_repo);
        foreach (var arg in args) info.ArgumentList.Add(arg);
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";

        using var process = new Process { StartInfo = info };
        try
        {
            process.Start();
        }
        catch (Win32Exception)
        {
            throw new GitObjectsException("git could not be started. Install Git for Windows and make sure it is on the PATH.");
        }

        using var buffer = new MemoryStream();
        var readTask = process.StandardOutput.BaseStream.CopyToAsync(buffer, cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        var writeTask = WriteAsync(process, input, cancellationToken);

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(Timeout);
        try
        {
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            await Task.WhenAll(readTask, errorTask, writeTask).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }

            if (cancellationToken.IsCancellationRequested) throw;
            throw new GitObjectsException("git took too long.");
        }

        return (process.ExitCode, buffer.ToArray(), await errorTask.ConfigureAwait(false));
    }

    private static async Task WriteAsync(Process process, byte[]? input, CancellationToken cancellationToken)
    {
        try
        {
            if (input is not null) await process.StandardInput.BaseStream.WriteAsync(input, cancellationToken).ConfigureAwait(false);
            process.StandardInput.Close();
        }
        catch (IOException)
        {
        }
    }

    private static string FirstLine(string text)
    {
        var line = text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "no details were given";
        return line.Length <= 240 ? line : line[..240];
    }
}
