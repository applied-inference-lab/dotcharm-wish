namespace DotCharm.Wish.Middleware;

/// <summary>
/// Restricts the commands an SSH user is allowed to execute.
/// Interactive sessions (empty command) are passed through; disallowed commands exit with code 1.
/// </summary>
public static class AccessControlMiddleware
{
    public static WishMiddleware Middleware(params string[] allowedCommands) =>
        next => async session =>
        {
            if (session.Command.Count == 0)
            {
                await next(session).ConfigureAwait(false);
                return;
            }

            var requested = session.Command[0];
            foreach (var allowed in allowedCommands)
            {
                if (string.Equals(requested, allowed, StringComparison.Ordinal))
                {
                    await next(session).ConfigureAwait(false);
                    return;
                }
            }

            Wish.Println(session, "Command is not allowed: " + requested);
            await session.ExitAsync(1).ConfigureAwait(false);
        };
}
