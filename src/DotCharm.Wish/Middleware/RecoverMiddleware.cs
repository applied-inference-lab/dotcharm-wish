namespace DotCharm.Wish.Middleware;

/// <summary>
/// Recovers from unhandled exceptions in wrapped middlewares and downstream handlers,
/// logging the exception and stack trace without crashing the server.
/// </summary>
public static class RecoverMiddleware
{
    public static WishMiddleware Middleware(params WishMiddleware[] middlewares) =>
        MiddlewareWithLogger(null, middlewares);

    public static WishMiddleware MiddlewareWithLogger(IWishLogger? logger, params WishMiddleware[] middlewares)
    {
        logger ??= new TextWriterWishLogger(Console.Error);

        SshHandler wrapped = static _ => Task.CompletedTask;
        foreach (var mw in middlewares)
            wrapped = mw(wrapped);

        return next => async session =>
        {
            await GuardAsync(logger, () => wrapped(session)).ConfigureAwait(false);
            await GuardAsync(logger, () => next(session)).ConfigureAwait(false);
        };
    }

    private static async Task GuardAsync(IWishLogger logger, Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.Log("panic: {0}\n{1}", ex.Message, ex.StackTrace ?? string.Empty);
        }
    }
}
