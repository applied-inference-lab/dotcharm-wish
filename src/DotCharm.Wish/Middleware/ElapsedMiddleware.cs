using System.Diagnostics;

namespace DotCharm.Wish.Middleware;

/// <summary>
/// Prints the elapsed duration of a session when it completes.
/// Place this last in the middleware chain to measure the full session duration.
/// </summary>
public static class ElapsedMiddleware
{
    public static WishMiddleware Middleware() =>
        next => async session =>
        {
            var sw = Stopwatch.StartNew();
            await next(session).ConfigureAwait(false);
            sw.Stop();
            var nl = session.Pty is not null ? "\r\n" : "\n";
            Wish.Printf(session, "elapsed time: {0}" + nl, sw.Elapsed);
        };

    public static WishMiddleware MiddlewareWithFormat(string format) =>
        next => async session =>
        {
            var sw = Stopwatch.StartNew();
            await next(session).ConfigureAwait(false);
            sw.Stop();
            Wish.Printf(session, format, sw.Elapsed);
        };
}
