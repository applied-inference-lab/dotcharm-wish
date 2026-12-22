using System.Collections.Concurrent;
using System.Text;
using DotCharm.Wish.Ssh;

namespace DotCharm.Wish;

/// <summary>
/// Handles an incoming SSH session.
/// </summary>
public delegate Task SshHandler(ISshSession session);

/// <summary>
/// Wraps an <see cref="SshHandler"/> to form a Wish middleware pipeline.
/// </summary>
public delegate SshHandler WishMiddleware(SshHandler next);

/// <summary>
/// Configures a <see cref="WishServer"/> instance.
/// </summary>
public delegate void WishServerOption(WishServer server);

/// <summary>
/// Authentication and subsystem handler delegates.
/// </summary>
public delegate bool PublicKeyAuthHandler(SshContext context, SshPublicKey key);
public delegate bool PasswordAuthHandler(SshContext context, string password);
public delegate bool KeyboardInteractiveAuthHandler(SshContext context, Func<string, IReadOnlyList<(string Question, bool Echo)>, string[]> challenger);
public delegate string BannerHandler(SshContext context);
public delegate Task SubsystemHandler(ISshSession session);

/// <summary>
/// Wish SSH server hosting a middleware pipeline over a pluggable <see cref="ISshTransport"/>.
/// </summary>
public sealed class WishServer : IAsyncDisposable, IDisposable
{
    private readonly List<byte[]> _hostKeys = [];
    private readonly ConcurrentDictionary<string, SubsystemHandler> _subsystemHandlers = new(StringComparer.Ordinal);
    private CancellationTokenSource? _cts;

    public string Address { get; set; } = ":2222";
    public string Version { get; set; } = "DotCharm.Wish";
    public string? Banner { get; set; }
    public BannerHandler? BannerHandler { get; set; }
    public SshHandler Handler { get; set; } = static _ => Task.CompletedTask;
    public PublicKeyAuthHandler? PublicKeyHandler { get; set; }
    public PasswordAuthHandler? PasswordHandler { get; set; }
    public KeyboardInteractiveAuthHandler? KeyboardInteractiveHandler { get; set; }
    public TimeSpan IdleTimeout { get; set; }
    public TimeSpan MaxTimeout { get; set; }
    public ISshTransport? Transport { get; set; }
    public IReadOnlyList<byte[]> HostKeys => _hostKeys;
    public IDictionary<string, SubsystemHandler> SubsystemHandlers => _subsystemHandlers;

    public void AddHostKey(byte[] pemBytes) => _hostKeys.Add(pemBytes);

    /// <summary>
    /// Applies an option to this server.
    /// </summary>
    public void SetOption(WishServerOption option)
    {
        ArgumentNullException.ThrowIfNull(option);
        option(this);
    }

    /// <summary>
    /// Starts the configured transport and listens until cancelled or stopped.
    /// </summary>
    public async Task ListenAndServeAsync(CancellationToken cancellationToken = default)
    {
        Transport ??= new OpenSshTransport();
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await Transport.StartAsync(this, _cts.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// Dispatches a single <see cref="ISshSession"/> through subsystems (if requested) or the configured <see cref="Handler"/>.
    /// </summary>
    public async Task DispatchSessionAsync(ISshSession session)
    {
        ArgumentNullException.ThrowIfNull(session);

        if (!string.IsNullOrEmpty(session.Subsystem) &&
            _subsystemHandlers.TryGetValue(session.Subsystem, out var subHandler))
        {
            await subHandler(session).ConfigureAwait(false);
            return;
        }

        await Handler(session).ConfigureAwait(false);
    }

    /// <summary>
    /// Checks whether a connection is authorized under the configured auth handlers.
    /// By default (when no auth handlers are configured), connections are accepted (matching Charm's Wish).
    /// </summary>
    public bool AuthorizePublicKey(SshContext context, SshPublicKey key) =>
        PublicKeyHandler is null || PublicKeyHandler(context, key);

    public bool AuthorizePassword(SshContext context, string password) =>
        PasswordHandler is null || PasswordHandler(context, password);

    public string? ResolveBanner(SshContext context) =>
        BannerHandler is not null ? BannerHandler(context) : Banner;

    public async Task CloseAsync(CancellationToken cancellationToken = default)
    {
        if (_cts is not null)
            await _cts.CancelAsync().ConfigureAwait(false);
        if (Transport is not null)
            await Transport.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    public async ValueTask DisposeAsync()
    {
        await CloseAsync().ConfigureAwait(false);
        if (Transport is not null)
            await Transport.DisposeAsync().ConfigureAwait(false);
        _cts?.Dispose();
    }
}
