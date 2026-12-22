namespace DotCharm.Wish.Middleware;

/// <summary>
/// Blocks connections that do not have an active PTY, exiting with code 1.
/// </summary>
public static class ActiveTermMiddleware
{
    public static WishMiddleware Middleware() =>
        next => async session =>
        {
            if (session.Pty is not null)
            {
                await next(session).ConfigureAwait(false);
                return;
            }

            Wish.Println(session, "Requires an active PTY");
            await session.ExitAsync(1).ConfigureAwait(false);
        };
}
