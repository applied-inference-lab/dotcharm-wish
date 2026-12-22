using DotCharm.Wish;
using DotCharm.Wish.Middleware;
using DotCharm.Wish.Ssh;

if (args is ["--ssh-bridge", var endpoint, ..])
    return await OpenSshBridgeClient.RunAsync(endpoint);

var root = Path.Combine(Path.GetTempPath(), "dotcharm-wish-data");
var scpRoot = Path.Combine(root, "scp");
var gitRoot = Path.Combine(root, "repos");
Directory.CreateDirectory(scpRoot);
Directory.CreateDirectory(gitRoot);
await GitMiddleware.EnsureBareRepoAsync(Path.Combine(gitRoot, "demo.git"));

var scpHandler = new FileSystemScpHandler(scpRoot);
var hooks = new AllowAllGitHooks();
var limiter = RateLimiterMiddleware.NewRateLimiter(permitsPerSecond: 2, burst: 5, maxEntries: 100);

await using var server = Wish.NewServer(
    WishOptions.WithAddress("127.0.0.1:2233"),
    WishOptions.WithMiddleware(
        _ => s => { Wish.Println(s, "Use scp or git over SSH!"); return Task.CompletedTask; },
        ScpMiddleware.Middleware(scpHandler, scpHandler),
        GitMiddleware.Middleware(gitRoot, hooks),
        RateLimiterMiddleware.Middleware(limiter),
        RecoverMiddleware.Middleware(),
        LoggingMiddleware.Middleware()));

Console.Error.WriteLine($"DotCharm.Wish ScpAndGitSample listening on 127.0.0.1:2233 (scp={scpRoot}, git={gitRoot})");
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
await server.ListenAndServeAsync(cts.Token);
return 0;

sealed class AllowAllGitHooks : IGitHooks
{
    public GitAccessLevel AuthRepo(string repo, SshPublicKey? key) => GitAccessLevel.ReadWriteAccess;
    public void Push(string repo, SshPublicKey? key) => Console.Error.WriteLine($"[git] push to {repo}");
    public void Fetch(string repo, SshPublicKey? key) => Console.Error.WriteLine($"[git] fetch from {repo}");
}
