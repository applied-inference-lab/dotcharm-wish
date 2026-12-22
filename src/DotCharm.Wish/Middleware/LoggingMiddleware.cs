using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace DotCharm.Wish.Middleware;

/// <summary>
/// Minimal logger interface matching Wish's <c>logging.Logger</c>.
/// </summary>
public interface IWishLogger
{
    void Log(string format, params object?[] args);
}

internal sealed class TextWriterWishLogger(TextWriter writer) : IWishLogger
{
    public void Log(string format, params object?[] args) =>
        writer.WriteLine(args.Length == 0 ? format : string.Format(format, args));
}

/// <summary>
/// Connection logging middleware (plain and structured).
/// </summary>
public static class LoggingMiddleware
{
    public static WishMiddleware Middleware() =>
        MiddlewareWithLogger(new TextWriterWishLogger(Console.Error));

    public static WishMiddleware MiddlewareWithLogger(IWishLogger logger) =>
        next => async session =>
        {
            var sw = Stopwatch.StartNew();
            bool hasPublicKey = session.PublicKey is not null;
            var pty = session.Pty;
            logger.Log(
                "{0} connect {1} {2} [{3}] {4} {5} {6} {7}",
                session.User,
                session.RemoteEndPoint,
                hasPublicKey,
                string.Join(' ', session.Command),
                pty?.Term ?? string.Empty,
                pty?.Window.Width ?? 0,
                pty?.Window.Height ?? 0,
                session.Context.ClientVersion);

            await next(session).ConfigureAwait(false);

            sw.Stop();
            logger.Log(
                "{0} disconnect {1}",
                session.RemoteEndPoint,
                sw.Elapsed);
        };

    public static WishMiddleware StructuredMiddleware(ILogger? logger = null, LogLevel level = LogLevel.Information) =>
        StructuredMiddlewareWithLogger(logger ?? new ConsoleStructuredLogger(), level);

    public static WishMiddleware StructuredMiddlewareWithLogger(ILogger logger, LogLevel level = LogLevel.Information) =>
        next => async session =>
        {
            var sw = Stopwatch.StartNew();
            bool hasPublicKey = session.PublicKey is not null;
            var pty = session.Pty;

            logger.Log(
                level,
                "connect user={User} remote-addr={RemoteAddr} public-key={PublicKey} command={Command} term={Term} width={Width} height={Height} client-version={ClientVersion}",
                session.User,
                session.RemoteEndPoint.ToString(),
                hasPublicKey,
                string.Join(' ', session.Command),
                pty?.Term ?? string.Empty,
                pty?.Window.Width ?? 0,
                pty?.Window.Height ?? 0,
                session.Context.ClientVersion);

            await next(session).ConfigureAwait(false);

            sw.Stop();
            logger.Log(
                level,
                "disconnect user={User} remote-addr={RemoteAddr} duration={Duration}",
                session.User,
                session.RemoteEndPoint.ToString(),
                sw.Elapsed);
        };

    private sealed class ConsoleStructuredLogger : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Console.Error.WriteLine($"[{logLevel}] {formatter(state, exception)}");
        }
    }
}
