using DotCharm.BubbleTea;
using DotCharm.Lipgloss;
using DotCharm.Wish.Ssh;

namespace DotCharm.Wish.Middleware;

/// <summary>
/// Creates a Bubble Tea <see cref="IModel"/> and <see cref="ProgramOption"/>s for an SSH session.
/// </summary>
public delegate (IModel? Model, ProgramOption[] Options) BubbleTeaHandler(ISshSession session);

/// <summary>
/// Creates a <see cref="Program"/> directly for an SSH session (useful when you need a reference to <see cref="Program.Send"/>).
/// </summary>
public delegate Program? BubbleTeaProgramHandler(ISshSession session);

/// <summary>
/// Serves <see cref="DotCharm.BubbleTea"/> applications over SSH, wiring session streams,
/// environment, color profile, and live window resize events.
/// </summary>
public static class BubbleTeaMiddleware
{
    public static WishMiddleware Middleware(BubbleTeaHandler handler) =>
        MiddlewareWithProgramHandler(session =>
        {
            var (model, opts) = handler(session);
            if (model is null)
                return null;

            var allOpts = opts.Concat(MakeOptions(session)).ToArray();
            return new Program(model, allOpts);
        });

    public static WishMiddleware MiddlewareWithProgramHandler(BubbleTeaProgramHandler handler) =>
        next => async session =>
        {
            var program = handler(session);
            if (program is null)
            {
                await next(session).ConfigureAwait(false);
                return;
            }

            if (session.Pty is null)
            {
                await Wish.FatallnAsync(session, "no active terminal, skipping").ConfigureAwait(false);
                return;
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(session.Context.CancellationToken);
            Task? resizeTask = null;

            if (session.WindowChanges is { } windowChanges)
            {
                resizeTask = Task.Run(async () =>
                {
                    try
                    {
                        await foreach (var win in windowChanges.ReadAllAsync(cts.Token).ConfigureAwait(false))
                        {
                            program.Send(new WindowSizeMsg(win.Width, win.Height));
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        // Normal shutdown
                    }
                    catch
                    {
                        program.Quit();
                    }
                }, CancellationToken.None);
            }

            try
            {
                await program.RunAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Session closed or cancelled
            }
            catch (Exception ex)
            {
                await Wish.ErrorlnAsync(session, $"app exit with error: {ex.Message}").ConfigureAwait(false);
            }
            finally
            {
                try { program.Kill(); } catch (ObjectDisposedException) { }
                await cts.CancelAsync().ConfigureAwait(false);
                if (resizeTask is not null)
                {
                    try { await resizeTask.ConfigureAwait(false); } catch { }
                }
            }

            await next(session).ConfigureAwait(false);
        };

    /// <summary>
    /// Builds <see cref="ProgramOption"/>s that bind <see cref="ISshSession"/> input/output streams,
    /// environment variables, color profile, initial window size, and suspend-to-resume filtering.
    /// </summary>
    public static ProgramOption[] MakeOptions(ISshSession session)
    {
        var envs = new Dictionary<string, string>(session.Environment, StringComparer.Ordinal);
        var opts = new List<ProgramOption>
        {
            ProgramOptions.WithInput(session.InputStream),
            ProgramOptions.WithOutput(session.OutputStream),
            ProgramOptions.WithFilter((_, msg) => msg is SuspendMsg ? new ResumeMsg() : msg),
        };

        if (session.Pty is { } pty)
        {
            if (!string.IsNullOrEmpty(pty.Term))
                envs["TERM"] = pty.Term;

            opts.Add(ProgramOptions.WithWindowSize(pty.Window.Width, pty.Window.Height));
            opts.Add(ProgramOptions.WithColorProfile(DetectColorProfileFromEnv(envs)));
        }

        opts.Add(ProgramOptions.WithEnvironment(envs));
        return [.. opts];
    }

    private static ColorProfile DetectColorProfileFromEnv(IReadOnlyDictionary<string, string> env)
    {
        if (env.TryGetValue("NO_COLOR", out var noColor) && !string.IsNullOrEmpty(noColor))
            return ColorProfile.Ascii;

        if (env.TryGetValue("CLICOLOR_FORCE", out var force) && force is not "" and not "0")
            return ColorProfile.TrueColor;

        if (env.TryGetValue("COLORTERM", out var colorTerm) &&
            (colorTerm.Contains("truecolor", StringComparison.OrdinalIgnoreCase) ||
             colorTerm.Contains("24bit", StringComparison.OrdinalIgnoreCase)))
        {
            return ColorProfile.TrueColor;
        }

        if (env.TryGetValue("TERM", out var term))
        {
            if (term.Equals("dumb", StringComparison.OrdinalIgnoreCase))
                return ColorProfile.Ascii;
            if (term.Contains("256color", StringComparison.OrdinalIgnoreCase))
                return ColorProfile.Ansi256;
            if (term.Contains("direct", StringComparison.OrdinalIgnoreCase))
                return ColorProfile.TrueColor;
        }

        return ColorProfile.Ansi;
    }
}
