using DotCharm.Wish;
using DotCharm.Wish.Middleware;
using DotCharm.Wish.Ssh;

// Supports both `sshd ForceCommand` (--ssh-bridge <endpoint>) and standalone broker daemon mode.
if (args is ["--ssh-bridge", var endpoint, ..])
    return await OpenSshBridgeClient.RunAsync(endpoint);

var address = args.Length > 0 ? args[0] : "127.0.0.1:2230";

await using var server = Wish.NewServer(
    WishOptions.WithAddress(address),
    WishOptions.WithBanner("Welcome to DotCharm.Wish!\r\n"),
    WishOptions.WithMiddleware(
        next => async session =>
        {
            Wish.Println(session, $"Hello, {session.User}! Connected from {session.RemoteEndPoint}.");
            await next(session);
        },
        ActiveTermMiddleware.Middleware(),
        ElapsedMiddleware.Middleware(),
        CommentMiddleware.Middleware("See you next time!"),
        LoggingMiddleware.Middleware()));

Console.Error.WriteLine($"DotCharm.Wish SimpleSample listening on {address}");
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
await server.ListenAndServeAsync(cts.Token);
return 0;
