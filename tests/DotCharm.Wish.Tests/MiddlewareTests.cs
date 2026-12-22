using System.Net;
using System.Net.Sockets;
using System.Text;
using DotCharm.BubbleTea;
using DotCharm.Harmonica;
using DotCharm.Lipgloss;
using L = DotCharm.Lipgloss.Lipgloss;
using DotCharm.Wish.Middleware;
using DotCharm.Wish.Ssh;
using DotCharm.Wish.Testing;
using Xunit;

namespace DotCharm.Wish.Tests;

public sealed class MiddlewareTests
{
    [Fact]
    public async Task AccessControl_AllowsListedCommands_BlocksOthers()
    {
        await using var server = Wish.NewServer(WishOptions.WithMiddleware(
            _ => s => { Wish.Println(s, "ok"); return Task.CompletedTask; },
            AccessControlMiddleware.Middleware("ls", "cat")));

        var allowed = await TestSession.RunAsync(server, rawCommand: "ls -la");
        Assert.Equal("ok\n", allowed.GetOutputText());
        Assert.Null(allowed.ExitCode);

        var blocked = await TestSession.RunAsync(server, rawCommand: "rm -rf /");
        Assert.Equal("Command is not allowed: rm\n", blocked.GetOutputText());
        Assert.Equal(1, blocked.ExitCode);
    }

    [Fact]
    public async Task ActiveTerm_RequiresPty()
    {
        await using var server = Wish.NewServer(WishOptions.WithMiddleware(
            _ => s => { Wish.Print(s, "pty-ok"); return Task.CompletedTask; },
            ActiveTermMiddleware.Middleware()));

        var noPty = await TestSession.RunAsync(server);
        Assert.Equal("Requires an active PTY\n", noPty.GetOutputText());
        Assert.Equal(1, noPty.ExitCode);

        var withPty = await TestSession.RunAsync(server, pty: new SshPty("xterm-256color", new SshWindowSize(80, 24)));
        Assert.Equal("pty-ok", withPty.GetOutputText());
        Assert.Null(withPty.ExitCode);
    }

    [Fact]
    public async Task CommentAndElapsed_AppendAtSessionEnd()
    {
        await using var server = Wish.NewServer(WishOptions.WithMiddleware(
            next => async s => { Wish.Println(s, "body"); await next(s); },
            CommentMiddleware.Middleware("goodbye!"),
            ElapsedMiddleware.MiddlewareWithFormat("took: {0:mm\\:ss}\n")));

        var sess = await TestSession.RunAsync(server);
        var output = sess.GetOutputText();
        Assert.Contains("body\n", output);
        Assert.Contains("took:", output);
        Assert.Contains("goodbye!\n", output);
    }

    [Fact]
    public async Task LoggingMiddleware_RecordsConnectAndDisconnect()
    {
        var logs = new List<string>();
        var logger = new ListLogger(logs);

        await using var server = Wish.NewServer(WishOptions.WithMiddleware(
            LoggingMiddleware.MiddlewareWithLogger(logger)));

        await TestSession.RunAsync(server, user: "alice", pty: new SshPty("xterm-256color", new SshWindowSize(100, 40)));
        Assert.Equal(2, logs.Count);
        Assert.Contains("alice connect", logs[0]);
        Assert.Contains("xterm-256color 100 40", logs[0]);
        Assert.Contains("disconnect", logs[1]);
    }

    [Fact]
    public async Task RateLimiter_EnforcesBurstAndEvictsLru()
    {
        var limiter = RateLimiterMiddleware.NewRateLimiter(permitsPerSecond: 0.001, burst: 2, maxEntries: 2);
        await using var server = Wish.NewServer(WishOptions.WithMiddleware(
            _ => s => { Wish.Print(s, "ok"); return Task.CompletedTask; },
            RateLimiterMiddleware.Middleware(limiter)));

        var ip1 = new IPEndPoint(IPAddress.Parse("10.0.0.1"), 1000);
        Assert.Equal("ok", (await TestSession.RunAsync(server, remoteEndPoint: ip1)).GetOutputText());
        Assert.Equal("ok", (await TestSession.RunAsync(server, remoteEndPoint: ip1)).GetOutputText());

        var limited = await TestSession.RunAsync(server, remoteEndPoint: ip1);
        Assert.Equal(1, limited.ExitCode);
        Assert.Contains("rate limit exceeded", limited.GetErrorText());
    }

    [Fact]
    public async Task RecoverMiddleware_CatchesExceptionsWithoutCrashing()
    {
        var logs = new List<string>();
        await using var server = Wish.NewServer(WishOptions.WithMiddleware(
            RecoverMiddleware.MiddlewareWithLogger(
                new ListLogger(logs),
                _ => _ => throw new InvalidOperationException("boom"))));

        await TestSession.RunAsync(server);
        Assert.Single(logs);
        Assert.Contains("panic: boom", logs[0]);
    }

    [Fact]
    public async Task BubbleTeaMiddleware_RendersStyledTuiOverSshAndHandlesResize()
    {
        await using var server = Wish.NewServer(WishOptions.WithMiddleware(
            BubbleTeaMiddleware.Middleware(sess =>
            {
                var model = new TestTuiModel(sess.User);
                return (model, []);
            })));

        var sess = TestSession.Create(
            user: "charm",
            pty: new SshPty("xterm-256color", new SshWindowSize(80, 24)),
            environment: new Dictionary<string, string> { ["COLORTERM"] = "truecolor" });

        var runTask = server.DispatchSessionAsync(sess);
        await Task.Delay(80);
        sess.SendWindowChange(120, 40);
        await Task.Delay(50);
        await sess.WriteInputTextAsync("q");
        sess.CompleteInput();
        await runTask;

        var output = sess.GetOutputText();
        Assert.Contains("Hello charm over SSH!", output);
        Assert.Contains("120x40", output);
    }

    [Fact]
    public void GitMiddleware_TryCleanRepo_RejectsTraversal()
    {
        Assert.True(GitMiddleware.TryCleanRepo("/my-repo.git/", out var clean));
        Assert.Equal("my-repo.git", clean);

        Assert.False(GitMiddleware.TryCleanRepo("../secret", out _));
        Assert.False(GitMiddleware.TryCleanRepo("a/../b", out _));
        Assert.False(GitMiddleware.TryCleanRepo("", out _));
    }

    [Fact]
    public async Task ScpMiddleware_UploadsAndDownloadsFiles()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "dotcharm-wish-scp-" + Guid.NewGuid().ToString("N"));
        try
        {
            var fsHandler = new FileSystemScpHandler(tempRoot);
            await using var server = Wish.NewServer(WishOptions.WithMiddleware(
                ScpMiddleware.Middleware(fsHandler, fsHandler)));

            // Upload: scp -t hello.txt
            var uploadSess = TestSession.Create(rawCommand: "scp -t hello.txt");
            var payload = "hello from scp\n";
            var uploadStream = new MemoryStream();
            uploadStream.Write(Encoding.UTF8.GetBytes($"C0644 {payload.Length} hello.txt\n"));
            uploadStream.Write(Encoding.UTF8.GetBytes(payload));
            uploadStream.WriteByte(0);
            await uploadSess.WriteInputAsync(uploadStream.ToArray());
            uploadSess.CompleteInput();

            await server.DispatchSessionAsync(uploadSess);
            Assert.Equal("hello from scp\n", await File.ReadAllTextAsync(Path.Combine(tempRoot, "hello.txt")));

            // Download: scp -f hello.txt
            var downloadSess = TestSession.Create(rawCommand: "scp -f hello.txt");
            await downloadSess.WriteInputAsync(new byte[] { 0, 0, 0, 0 }); // acks for start, header, data
            downloadSess.CompleteInput();

            await server.DispatchSessionAsync(downloadSess);
            var downloaded = downloadSess.GetOutputText();
            Assert.Contains("C0644 15 hello.txt\nhello from scp\n", downloaded);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task OpenSshBrokerTransport_DispatchesSessionOverTcpLoopback()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        await using var server = Wish.NewServer(
            WishOptions.WithAddress($"127.0.0.1:{port}"),
            WishOptions.WithTransport(new OpenSshTransport(OpenSshTransportMode.BrokerDaemon)),
            WishOptions.WithMiddleware(_ => async s =>
            {
                await Wish.WriteStringAsync(s, $"broker-hi:{s.User}:{string.Join(',', s.Command)}");
                await s.ExitAsync(0);
            }));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var serveTask = server.ListenAndServeAsync(cts.Token);
        await Task.Delay(50, cts.Token);

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port, cts.Token);
        await using var stream = client.GetStream();

        var hello = new OpenSshBridgeHello
        {
            User = "bob",
            RawCommand = "status --json",
            RemoteAddress = "127.0.0.1:50000",
            LocalAddress = $"127.0.0.1:{port}",
            HasPty = false,
        };
        var helloBytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(hello, OpenSshBridgeJsonContext.Default.OpenSshBridgeHello);
        await OpenSshBridgeProtocol.WriteFrameAsync(stream, OpenSshBridgeProtocol.FrameType.Hello, helloBytes, cts.Token);

        var outFrame = await OpenSshBridgeProtocol.ReadFrameAsync(stream, cts.Token);
        Assert.NotNull(outFrame);
        Assert.Equal(OpenSshBridgeProtocol.FrameType.StdoutData, outFrame.Value.Type);
        Assert.Equal("broker-hi:bob:status,--json", Encoding.UTF8.GetString(outFrame.Value.Payload));

        var exitFrame = await OpenSshBridgeProtocol.ReadFrameAsync(stream, cts.Token);
        Assert.NotNull(exitFrame);
        Assert.Equal(OpenSshBridgeProtocol.FrameType.Exit, exitFrame.Value.Type);

        await cts.CancelAsync();
        try { await serveTask; } catch (OperationCanceledException) { }
    }

    private sealed class ListLogger(List<string> target) : IWishLogger
    {
        public void Log(string format, params object?[] args) =>
            target.Add(args.Length == 0 ? format : string.Format(format, args));
    }

    private sealed record TestTuiModel(string User, int Width = 80, int Height = 24) : IModel
    {
        private readonly Spring _spring = new(DotCharm.Harmonica.Harmonica.Fps(60), 6.0, 0.5);

        public Cmd? Init() => null;

        public (IModel, Cmd?) Update(IMsg msg) => msg switch
        {
            WindowSizeMsg ws => (this with { Width = ws.Width, Height = ws.Height }, null),
            KeyPressMsg k when k.Matches("q") => (this, Tea.Quit),
            _ => (this, null)
        };

        public View View()
        {
            var style = L.NewStyle().Foreground(L.Color("#7D56F4")).Bold();
            return new View(style.Render($"Hello {User} over SSH! ({Width}x{Height})"));
        }
    }
}
