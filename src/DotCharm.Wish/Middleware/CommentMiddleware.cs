namespace DotCharm.Wish.Middleware;

/// <summary>
/// Prints a comment at the end of an SSH session.
/// </summary>
public static class CommentMiddleware
{
    public static WishMiddleware Middleware(string comment) =>
        next => async session =>
        {
            await next(session).ConfigureAwait(false);
            Wish.Println(session, comment);
        };
}
