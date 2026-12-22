using System.Diagnostics;
using DotCharm.Wish.Ssh;

namespace DotCharm.Wish.Middleware;

/// <summary>
/// Repository access level returned by <see cref="IGitHooks.AuthRepo"/>.
/// </summary>
public enum GitAccessLevel
{
    NoAccess = 0,
    ReadOnlyAccess = 1,
    ReadWriteAccess = 2,
    AdminAccess = 3,
}

/// <summary>
/// Authorization and post-action hooks for <see cref="GitMiddleware"/>.
/// </summary>
public interface IGitHooks
{
    GitAccessLevel AuthRepo(string repo, SshPublicKey? key);
    void Push(string repo, SshPublicKey? key);
    void Fetch(string repo, SshPublicKey? key);
}

/// <summary>
/// Serves Git repositories over SSH (<c>git-receive-pack</c>, <c>git-upload-pack</c>, <c>git-upload-archive</c>).
/// </summary>
public static class GitMiddleware
{
    public const string ErrNotAuthed = "you are not authorized to do this";
    public const string ErrSystemMalfunction = "something went wrong";
    public const string ErrInvalidRepo = "invalid repo";

    public static WishMiddleware Middleware(string repoDir, IGitHooks hooks)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoDir);
        ArgumentNullException.ThrowIfNull(hooks);

        return next => async session =>
        {
            var cmd = session.Command;
            if (cmd.Count == 2)
            {
                var gitCmd = cmd[0];
                if (!TryCleanRepo(cmd[1], out var repo))
                {
                    await GitFatalAsync(session, ErrInvalidRepo).ConfigureAwait(false);
                    return;
                }

                var pk = session.PublicKey;
                var access = hooks.AuthRepo(repo, pk);

                switch (gitCmd)
                {
                    case "git-receive-pack":
                        if (access is GitAccessLevel.ReadWriteAccess or GitAccessLevel.AdminAccess)
                        {
                            var exitCode = await RunGitPackAsync(session, gitCmd, repoDir, repo).ConfigureAwait(false);
                            if (exitCode != 0)
                                await GitFatalAsync(session, ErrSystemMalfunction).ConfigureAwait(false);
                            else
                                hooks.Push(repo, pk);
                        }
                        else
                        {
                            await GitFatalAsync(session, ErrNotAuthed).ConfigureAwait(false);
                        }
                        return;

                    case "git-upload-archive":
                    case "git-upload-pack":
                        if (access is GitAccessLevel.ReadOnlyAccess or GitAccessLevel.ReadWriteAccess or GitAccessLevel.AdminAccess)
                        {
                            var repoPath = Path.Combine(repoDir, repo);
                            if (!Directory.Exists(repoPath))
                            {
                                await GitFatalAsync(session, ErrInvalidRepo).ConfigureAwait(false);
                                return;
                            }

                            var exitCode = await RunGitPackAsync(session, gitCmd, repoDir, repo).ConfigureAwait(false);
                            if (exitCode != 0)
                                await GitFatalAsync(session, ErrSystemMalfunction).ConfigureAwait(false);
                            else
                                hooks.Fetch(repo, pk);
                        }
                        else
                        {
                            await GitFatalAsync(session, ErrNotAuthed).ConfigureAwait(false);
                        }
                        return;
                }
            }

            await next(session).ConfigureAwait(false);
        };
    }

    /// <summary>
    /// Normalizes a requested repository path and rejects path traversal attempts.
    /// </summary>
    public static bool TryCleanRepo(string rawRepo, out string clean)
    {
        clean = string.Empty;
        if (string.IsNullOrWhiteSpace(rawRepo))
            return false;

        var normalized = rawRepo.Replace('\\', '/').Trim('/');
        if (string.IsNullOrEmpty(normalized))
            return false;

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var seg in segments)
        {
            if (seg is "." or "..")
                return false;
        }

        clean = string.Join('/', segments);
        return true;
    }

    /// <summary>
    /// Initializes a bare Git repository at <paramref name="path"/> if it does not already exist.
    /// </summary>
    public static async Task EnsureBareRepoAsync(string path, CancellationToken cancellationToken = default)
    {
        if (Directory.Exists(Path.Combine(path, "objects")) && File.Exists(Path.Combine(path, "HEAD")))
            return;

        Directory.CreateDirectory(path);
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "git",
                ArgumentList = { "init", "--bare", path },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            }
        };
        proc.Start();
        await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        if (proc.ExitCode != 0)
        {
            var err = await proc.StandardError.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException($"git init --bare failed: {err}");
        }
    }

    private static async Task<int> RunGitPackAsync(ISshSession session, string gitCmd, string repoDir, string repo)
    {
        var repoPath = Path.GetFullPath(Path.Combine(repoDir, repo));
        var rootFull = Path.GetFullPath(repoDir);
        if (!repoPath.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
            return 1;

        var cmd = Wish.CommandContext(session.Context.CancellationToken, session, gitCmd, repoPath);
        return await cmd.RunAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Writes a Git pkt-line formatted error message to the session and exits with code 1.
    /// </summary>
    public static async Task GitFatalAsync(ISshSession session, string message)
    {
        var payload = $"\x02{message}\n";
        var pkt = $"{payload.Length + 4:x4}{payload}";
        await Wish.WriteStringAsync(session, pkt).ConfigureAwait(false);
        await session.ExitAsync(1).ConfigureAwait(false);
        await session.CloseAsync().ConfigureAwait(false);
    }
}
