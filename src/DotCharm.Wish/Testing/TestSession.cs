using System.Net;
using System.Text;
using System.Threading.Channels;
using DotCharm.Wish.Ssh;

namespace DotCharm.Wish.Testing;

/// <summary>
/// In-memory SSH session and client/server harness for deterministic testing of Wish servers and middlewares,
/// matching Charmbracelet's <c>wish/testsession</c>.
/// </summary>
public static class TestSession
{
    public static InMemorySshSession Create(
        string user = "testuser",
        string? rawCommand = null,
        SshPty? pty = null,
        SshPublicKey? publicKey = null,
        EndPoint? remoteEndPoint = null,
        IReadOnlyDictionary<string, string>? environment = null,
        CancellationToken cancellationToken = default)
    {
        var cmd = string.IsNullOrWhiteSpace(rawCommand)
            ? []
            : OpenSshTransport.SplitCommandLine(rawCommand);

        return new InMemorySshSession(
            user,
            remoteEndPoint ?? new IPEndPoint(IPAddress.Loopback, 12345),
            new IPEndPoint(IPAddress.Loopback, 2222),
            cmd,
            rawCommand ?? string.Empty,
            environment ?? new Dictionary<string, string>(StringComparer.Ordinal),
            pty,
            publicKey,
            cancellationToken);
    }

    public static async Task<InMemorySshSession> RunAsync(
        WishServer server,
        string user = "testuser",
        string? rawCommand = null,
        SshPty? pty = null,
        SshPublicKey? publicKey = null,
        EndPoint? remoteEndPoint = null,
        IReadOnlyDictionary<string, string>? environment = null,
        string? stdinText = null,
        CancellationToken cancellationToken = default)
    {
        var session = Create(user, rawCommand, pty, publicKey, remoteEndPoint, environment, cancellationToken);
        if (!string.IsNullOrEmpty(stdinText))
        {
            await session.WriteInputAsync(Encoding.UTF8.GetBytes(stdinText), cancellationToken).ConfigureAwait(false);
            session.CompleteInput();
        }
        await server.DispatchSessionAsync(session).ConfigureAwait(false);
        return session;
    }
}

/// <summary>
/// In-memory <see cref="ISshSession"/> with bidirectional pipe streams for testing.
/// </summary>
public sealed class InMemorySshSession : ISshSession
{
    private readonly Channel<byte[]> _inChannel = Channel.CreateUnbounded<byte[]>();
    private readonly Channel<SshWindowSize>? _windowChannel;
    private readonly MemoryStream _outBuffer = new();
    private readonly MemoryStream _errBuffer = new();
    private readonly Lock _outLock = new();
    private readonly Lock _errLock = new();
    private readonly CancellationTokenSource _cts;

    public Stream InputStream { get; }
    public Stream OutputStream { get; }
    public Stream ErrorStream { get; }
    public string User { get; }
    public EndPoint RemoteEndPoint { get; }
    public EndPoint LocalEndPoint { get; }
    public IReadOnlyList<string> Command { get; }
    public string RawCommand { get; }
    public IReadOnlyDictionary<string, string> Environment { get; }
    public SshPty? Pty { get; }
    public ChannelReader<SshWindowSize>? WindowChanges => _windowChannel?.Reader;
    public bool EmulatedPty => Pty is not null;
    public SshPublicKey? PublicKey { get; }
    public SshContext Context { get; }
    public string? Subsystem { get; init; }
    public int? ExitCode { get; private set; }
    public bool IsClosed { get; private set; }

    public InMemorySshSession(
        string user,
        EndPoint remoteEndPoint,
        EndPoint localEndPoint,
        IReadOnlyList<string> command,
        string rawCommand,
        IReadOnlyDictionary<string, string> environment,
        SshPty? pty,
        SshPublicKey? publicKey,
        CancellationToken cancellationToken = default)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        User = user;
        RemoteEndPoint = remoteEndPoint;
        LocalEndPoint = localEndPoint;
        Command = command;
        RawCommand = rawCommand;
        Environment = environment;
        Pty = pty;
        PublicKey = publicKey;

        if (pty is not null)
            _windowChannel = Channel.CreateUnbounded<SshWindowSize>();

        Context = new SshContext
        {
            User = user,
            RemoteEndPoint = remoteEndPoint,
            LocalEndPoint = localEndPoint,
            CancellationToken = _cts.Token,
        };

        InputStream = new ChannelReadStream(_inChannel.Reader);
        OutputStream = new SyncMemoryStream(_outBuffer, _outLock);
        ErrorStream = new SyncMemoryStream(_errBuffer, _errLock);
    }

    public ValueTask WriteInputAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct = default) =>
        _inChannel.Writer.WriteAsync(bytes.ToArray(), ct);

    public ValueTask WriteInputTextAsync(string text, CancellationToken ct = default) =>
        WriteInputAsync(Encoding.UTF8.GetBytes(text), ct);

    public void CompleteInput() => _inChannel.Writer.TryComplete();

    public void SendWindowChange(int width, int height) =>
        _windowChannel?.Writer.TryWrite(new SshWindowSize(width, height));

    public string GetOutputText()
    {
        lock (_outLock)
            return Encoding.UTF8.GetString(_outBuffer.ToArray());
    }

    public string GetErrorText()
    {
        lock (_errLock)
            return Encoding.UTF8.GetString(_errBuffer.ToArray());
    }

    public byte[] GetOutputBytes()
    {
        lock (_outLock)
            return _outBuffer.ToArray();
    }

    public Task ExitAsync(int exitCode, CancellationToken cancellationToken = default)
    {
        ExitCode ??= exitCode;
        return Task.CompletedTask;
    }

    public void Exit(int exitCode) => ExitCode ??= exitCode;

    public async Task CloseAsync(CancellationToken cancellationToken = default)
    {
        IsClosed = true;
        CompleteInput();
        _windowChannel?.Writer.TryComplete();
        await _cts.CancelAsync().ConfigureAwait(false);
    }

    public void Dispose()
    {
        IsClosed = true;
        CompleteInput();
        _windowChannel?.Writer.TryComplete();
        _cts.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await CloseAsync().ConfigureAwait(false);
        _cts.Dispose();
    }

    private sealed class SyncMemoryStream(MemoryStream inner, Lock gate) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (gate) inner.Write(buffer, offset, count);
        }
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            lock (gate) inner.Write(buffer);
        }
    }
}
