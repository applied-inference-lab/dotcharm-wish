using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using DotCharm.Wish.Ssh;
using DotCharm.Wish.Testing;
using Xunit;

namespace DotCharm.Wish.Tests;

public sealed class WishCoreTests
{
    [Fact]
    public void NewServer_GeneratesDefaultHostKey_AndAppliesOptions()
    {
        using var server = Wish.NewServer(
            WishOptions.WithAddress(":2223"),
            WishOptions.WithVersion("TestWish/1.0"),
            WishOptions.WithBanner("Welcome!"),
            WishOptions.WithIdleTimeout(TimeSpan.FromMinutes(5)),
            WishOptions.WithMaxTimeout(TimeSpan.FromHours(1)));

        Assert.Equal(":2223", server.Address);
        Assert.Equal("TestWish/1.0", server.Version);
        Assert.Equal("Welcome!", server.Banner);
        Assert.Equal(TimeSpan.FromMinutes(5), server.IdleTimeout);
        Assert.Equal(TimeSpan.FromHours(1), server.MaxTimeout);
        Assert.NotEmpty(server.HostKeys);
    }

    [Fact]
    public async Task WithMiddleware_ExecutesLastToFirst_MatchingGoWish()
    {
        var order = new List<string>();
        WishMiddleware first = next => async s => { order.Add("first-before"); await next(s); order.Add("first-after"); };
        WishMiddleware second = next => async s => { order.Add("second-before"); await next(s); order.Add("second-after"); };

        await using var server = Wish.NewServer(WishOptions.WithMiddleware(first, second));
        await TestSession.RunAsync(server);

        Assert.Equal(["second-before", "first-before", "first-after", "second-after"], order);
    }

    [Fact]
    public async Task PrintAndErrorHelpers_WriteToSessionStreams()
    {
        await using var server = Wish.NewServer(WishOptions.WithMiddleware(next => async s =>
        {
            Wish.Print(s, "hello ");
            Wish.Printf(s, "{0}!", "world");
            Wish.Println(s, " line");
            Wish.Error(s, "err:");
            Wish.Errorf(s, "{0}", 42);
            await next(s);
        }));

        var sess = await TestSession.RunAsync(server);
        Assert.Equal("hello world! line\n", sess.GetOutputText());
        Assert.Equal("err:42", sess.GetErrorText());
    }

    [Fact]
    public async Task FatalHelpers_WriteStderrAndExitOne()
    {
        await using var server = Wish.NewServer(WishOptions.WithMiddleware(_ => s =>
        {
            Wish.Fatalln(s, "boom");
            return Task.CompletedTask;
        }));

        var sess = await TestSession.RunAsync(server);
        Assert.Equal("boom\n\r", sess.GetErrorText());
        Assert.Equal(1, sess.ExitCode);
        Assert.True(sess.IsClosed);
    }

    [Fact]
    public void AuthorizedKeys_ParsesAndAuthorizesMatchingKey()
    {
        var keyBytes = RandomNumberGenerator.GetBytes(32);
        var b64 = Convert.ToBase64String(keyBytes);
        var line = $"ssh-ed25519 {b64} alice@example";

        var tempFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tempFile, $"# comment\n\n{line}\n");
            using var server = Wish.NewServer(WishOptions.WithAuthorizedKeys(tempFile));

            Assert.True(SshPublicKey.TryParseAuthorizedKey(line, out var parsed, out _));
            Assert.NotNull(parsed);
            Assert.StartsWith("SHA256:", parsed.FingerprintSha256());

            var ctx = new SshContext { User = "alice", RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, 1) };
            Assert.True(server.AuthorizePublicKey(ctx, parsed));

            var other = new SshPublicKey("ssh-ed25519", RandomNumberGenerator.GetBytes(32));
            Assert.False(server.AuthorizePublicKey(ctx, other));
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task WishCommand_StreamsOutputFromSubprocess()
    {
        var (exe, args) = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? ("cmd.exe", new[] { "/c", "echo wish-cmd-ok" })
            : ("/bin/sh", new[] { "-c", "echo wish-cmd-ok" });

        await using var server = Wish.NewServer(WishOptions.WithMiddleware(_ => async s =>
        {
            var cmd = Wish.Command(s, exe, args);
            int code = await cmd.RunAsync();
            await s.ExitAsync(code);
        }));

        var sess = await TestSession.RunAsync(server);
        Assert.Equal(0, sess.ExitCode);
        Assert.Contains("wish-cmd-ok", sess.GetOutputText());
    }
}
