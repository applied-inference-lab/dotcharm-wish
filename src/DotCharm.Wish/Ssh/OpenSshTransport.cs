using System.Buffers.Binary;
using System.Collections;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace DotCharm.Wish.Ssh;

/// <summary>
/// Selects how <see cref="OpenSshTransport"/> integrates with OpenSSH <c>sshd</c>.
/// </summary>
public enum OpenSshTransportMode
{
    /// <summary>
    /// Automatically chooses <see cref="StdioSession"/> when <c>SSH_CONNECTION</c> or <c>SSH_CLIENT</c>
    /// is present in the environment, otherwise <see cref="BrokerDaemon"/>.
    /// </summary>
    Auto,

    /// <summary>
    /// Runs a single SSH session over standard input/output/error streams (for <c>sshd ForceCommand</c> or <c>Subsystem</c>).
    /// </summary>
    StdioSession,

    /// <summary>
    /// Listens on a Unix domain socket or TCP endpoint for <see cref="OpenSshBridgeClient"/> connections
    /// spawned by <c>sshd ForceCommand</c>, enabling multi-session shared state in one server process.
    /// </summary>
    BrokerDaemon,
}

/// <summary>
/// <see cref="ISshTransport"/> implementation backed by OpenSSH (<c>sshd</c> ForceCommand / Subsystem / Broker).
/// </summary>
public sealed class OpenSshTransport : ISshTransport
{
    private readonly OpenSshTransportMode _mode;
    private Socket? _listener;
    private string? _unixSocketPath;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;

    public OpenSshTransport(OpenSshTransportMode mode = OpenSshTransportMode.Auto)
    {
        _mode = mode;
    }

    public EndPoint? BoundEndPoint { get; private set; }

    public async Task StartAsync(WishServer server, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        var effectiveMode = _mode;
        if (effectiveMode == OpenSshTransportMode.Auto)
        {
            bool insideSshSession =
                !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SSH_CONNECTION")) ||
                !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SSH_CLIENT")) ||
                !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SSH_ORIGINAL_COMMAND"));
            effectiveMode = insideSshSession ? OpenSshTransportMode.StdioSession : OpenSshTransportMode.BrokerDaemon;
        }

        if (effectiveMode == OpenSshTransportMode.StdioSession)
        {
            await RunStdioSessionAsync(server, _cts.Token).ConfigureAwait(false);
            return;
        }

        await StartBrokerDaemonAsync(server, _cts.Token).ConfigureAwait(false);
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_cts is not null)
            await _cts.CancelAsync().ConfigureAwait(false);

        try { _listener?.Close(); } catch { }
        _listener?.Dispose();
        _listener = null;

        if (_acceptLoop is not null)
        {
            try { await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false); }
            catch { }
        }

        if (_unixSocketPath is not null && File.Exists(_unixSocketPath))
        {
            try { File.Delete(_unixSocketPath); } catch { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _cts?.Dispose();
    }

    private static async Task RunStdioSessionAsync(WishServer server, CancellationToken ct)
    {
        var env = ReadProcessEnvironment();
        var (remoteEp, localEp) = ParseSshConnection(env);
        var user = env.GetValueOrDefault("USER")
            ?? env.GetValueOrDefault("LOGNAME")
            ?? Environment.UserName;
        var rawCmd = env.GetValueOrDefault("SSH_ORIGINAL_COMMAND") ?? string.Empty;
        var cmdArgs = SplitCommandLine(rawCmd);

        bool hasPty = !Console.IsOutputRedirected ||
                      !string.IsNullOrEmpty(env.GetValueOrDefault("SSH_TTY")) ||
                      string.Equals(env.GetValueOrDefault("WISH_FORCE_PTY"), "1", StringComparison.Ordinal);

        SshPty? pty = null;
        Channel<SshWindowSize>? winChanges = null;
        PosixSignalRegistration? sigwinch = null;

        if (hasPty)
        {
            var term = env.GetValueOrDefault("TERM") ?? "xterm-256color";
            var size = GetCurrentWindowSize(env);
            pty = new SshPty(term, size);
            winChanges = Channel.CreateUnbounded<SshWindowSize>();

            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                sigwinch = PosixSignalRegistration.Create(PosixSignal.SIGWINCH, _ =>
                {
                    var updated = GetCurrentWindowSize(env);
                    winChanges.Writer.TryWrite(updated);
                });
            }
        }

        var ctx = new SshContext
        {
            User = user,
            RemoteEndPoint = remoteEp,
            LocalEndPoint = localEp,
            ServerVersion = $"SSH-2.0-{server.Version}",
            CancellationToken = ct,
        };

        using var rawPty = hasPty && !Console.IsInputRedirected ? OpenSshBridgeClient.RawPtyGuard.TryEnter() : null;
        var stdioIn = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? Console.OpenStandardInput()
            : new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle((nint)0, ownsHandle: false), FileAccess.Read, bufferSize: 1, isAsync: false);

        await using var session = new OpenSshStdioSession(
            stdioIn,
            Console.OpenStandardOutput(),
            Console.OpenStandardError(),
            user,
            remoteEp,
            localEp,
            cmdArgs,
            rawCmd,
            env,
            pty,
            winChanges?.Reader,
            ctx);

        try
        {
            await server.DispatchSessionAsync(session).ConfigureAwait(false);
        }
        finally
        {
            sigwinch?.Dispose();
            winChanges?.Writer.TryComplete();
        }
    }

    private async Task StartBrokerDaemonAsync(WishServer server, CancellationToken ct)
    {
        var addr = server.Address;
        if (addr.StartsWith("unix://", StringComparison.OrdinalIgnoreCase))
        {
            var path = addr["unix://".Length..];
            if (File.Exists(path))
                File.Delete(path);
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            _unixSocketPath = path;
            var ep = new UnixDomainSocketEndPoint(path);
            _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            _listener.Bind(ep);
            _listener.Listen(128);
            BoundEndPoint = ep;
        }
        else
        {
            var ep = ParseTcpEndPoint(addr);
            _listener = new Socket(ep.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            _listener.Bind(ep);
            _listener.Listen(128);
            BoundEndPoint = _listener.LocalEndPoint;
        }

        _acceptLoop = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                Socket client;
                try
                {
                    client = await _listener.AcceptAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch
                {
                    continue;
                }

                _ = HandleBrokerConnectionAsync(server, client, ct);
            }
        }, CancellationToken.None);

        try
        {
            await _acceptLoop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
    }

    private static async Task HandleBrokerConnectionAsync(WishServer server, Socket socket, CancellationToken serverCt)
    {
        using var connCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
        if (server.MaxTimeout > TimeSpan.Zero)
            connCts.CancelAfter(server.MaxTimeout);

        await using var netStream = new NetworkStream(socket, ownsSocket: true);
        try
        {
            var helloFrame = await OpenSshBridgeProtocol.ReadFrameAsync(netStream, connCts.Token).ConfigureAwait(false);
            if (helloFrame is null || helloFrame.Value.Type != OpenSshBridgeProtocol.FrameType.Hello)
                return;

            var hello = JsonSerializer.Deserialize(helloFrame.Value.Payload, OpenSshBridgeJsonContext.Default.OpenSshBridgeHello)
                ?? new OpenSshBridgeHello();

            var remoteEp = ParseEndPointOrDefault(hello.RemoteAddress, new IPEndPoint(IPAddress.Loopback, 0));
            var localEp = ParseEndPointOrDefault(hello.LocalAddress, new IPEndPoint(IPAddress.Loopback, 22));

            SshPublicKey? publicKey = null;
            if (!string.IsNullOrWhiteSpace(hello.PublicKeyLine) &&
                SshPublicKey.TryParseAuthorizedKey(hello.PublicKeyLine, out var parsedKey, out _))
            {
                publicKey = parsedKey;
            }

            var ctx = new SshContext
            {
                User = hello.User,
                RemoteEndPoint = remoteEp,
                LocalEndPoint = localEp,
                ClientVersion = hello.ClientVersion ?? "SSH-2.0-OpenSSH",
                ServerVersion = $"SSH-2.0-{server.Version}",
                CancellationToken = connCts.Token,
            };

            if (publicKey is not null && !server.AuthorizePublicKey(ctx, publicKey))
            {
                await OpenSshBridgeProtocol.WriteFrameAsync(
                    netStream,
                    OpenSshBridgeProtocol.FrameType.StderrData,
                    Encoding.UTF8.GetBytes("Permission denied (publickey).\r\n"),
                    CancellationToken.None).ConfigureAwait(false);
                await OpenSshBridgeProtocol.WriteExitAsync(netStream, 1, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            var banner = server.ResolveBanner(ctx);
            if (!string.IsNullOrEmpty(banner))
            {
                await OpenSshBridgeProtocol.WriteFrameAsync(
                    netStream,
                    OpenSshBridgeProtocol.FrameType.StderrData,
                    Encoding.UTF8.GetBytes(banner),
                    CancellationToken.None).ConfigureAwait(false);
            }

            SshPty? pty = hello.HasPty
                ? new SshPty(hello.Term ?? "xterm-256color", new SshWindowSize(hello.Width > 0 ? hello.Width : 80, hello.Height > 0 ? hello.Height : 24))
                : null;

            await using var session = new OpenSshBrokerSession(
                netStream,
                hello.User,
                remoteEp,
                localEp,
                SplitCommandLine(hello.RawCommand),
                hello.RawCommand,
                hello.Environment,
                pty,
                publicKey,
                ctx,
                hello.Subsystem);

            var pumpTask = session.PumpIncomingFramesAsync(connCts.Token);

            try
            {
                await server.DispatchSessionAsync(session).ConfigureAwait(false);
            }
            finally
            {
                await session.ExitAsync(session.ExitCode ?? 0, CancellationToken.None).ConfigureAwait(false);
                await session.CloseAsync(CancellationToken.None).ConfigureAwait(false);
                connCts.Cancel();
                try { await pumpTask.ConfigureAwait(false); } catch { }
            }
        }
        catch
        {
            // Connection terminated
        }
    }

    internal static Dictionary<string, string> ReadProcessEnvironment()
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (DictionaryEntry de in Environment.GetEnvironmentVariables())
        {
            if (de.Key is string k && de.Value is string v)
                dict[k] = v;
        }
        return dict;
    }

    internal static (EndPoint Remote, EndPoint Local) ParseSshConnection(IReadOnlyDictionary<string, string> env)
    {
        if (env.TryGetValue("SSH_CONNECTION", out var conn) && !string.IsNullOrWhiteSpace(conn))
        {
            var parts = conn.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 4 &&
                IPAddress.TryParse(parts[0], out var rip) && int.TryParse(parts[1], out int rport) &&
                IPAddress.TryParse(parts[2], out var lip) && int.TryParse(parts[3], out int lport))
            {
                return (new IPEndPoint(rip, rport), new IPEndPoint(lip, lport));
            }
        }
        if (env.TryGetValue("SSH_CLIENT", out var client) && !string.IsNullOrWhiteSpace(client))
        {
            var parts = client.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 &&
                IPAddress.TryParse(parts[0], out var rip) && int.TryParse(parts[1], out int rport))
            {
                return (new IPEndPoint(rip, rport), new IPEndPoint(IPAddress.Loopback, 22));
            }
        }
        return (new IPEndPoint(IPAddress.Loopback, 0), new IPEndPoint(IPAddress.Loopback, 22));
    }

    internal static SshWindowSize GetCurrentWindowSize(IReadOnlyDictionary<string, string> env)
    {
        try
        {
            if (!Console.IsOutputRedirected)
            {
                int w = Console.WindowWidth;
                int h = Console.WindowHeight;
                if (w > 0 && h > 0)
                    return new SshWindowSize(w, h);
            }
        }
        catch { }

        int envW = int.TryParse(env.GetValueOrDefault("COLUMNS"), out int cw) && cw > 0 ? cw : 80;
        int envH = int.TryParse(env.GetValueOrDefault("LINES"), out int ch) && ch > 0 ? ch : 24;
        return new SshWindowSize(envW, envH);
    }

    internal static IReadOnlyList<string> SplitCommandLine(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
            return [];

        var args = new List<string>();
        var sb = new StringBuilder();
        bool inSingle = false;
        bool inDouble = false;
        bool escaped = false;

        foreach (char c in commandLine)
        {
            if (escaped)
            {
                sb.Append(c);
                escaped = false;
                continue;
            }
            if (c == '\\' && !inSingle)
            {
                escaped = true;
                continue;
            }
            if (c == '\'' && !inDouble)
            {
                inSingle = !inSingle;
                continue;
            }
            if (c == '"' && !inSingle)
            {
                inDouble = !inDouble;
                continue;
            }
            if (char.IsWhiteSpace(c) && !inSingle && !inDouble)
            {
                if (sb.Length > 0)
                {
                    args.Add(sb.ToString());
                    sb.Clear();
                }
                continue;
            }
            sb.Append(c);
        }

        if (sb.Length > 0)
            args.Add(sb.ToString());

        return args;
    }

    internal static IPEndPoint ParseTcpEndPoint(string addr)
    {
        if (string.IsNullOrWhiteSpace(addr))
            return new IPEndPoint(IPAddress.Any, 2222);

        if (addr.StartsWith(':'))
        {
            int p = int.Parse(addr[1..]);
            return new IPEndPoint(IPAddress.Any, p);
        }

        int lastColon = addr.LastIndexOf(':');
        if (lastColon > 0 && int.TryParse(addr[(lastColon + 1)..], out int port))
        {
            var host = addr[..lastColon].Trim('[', ']');
            if (IPAddress.TryParse(host, out var ip))
                return new IPEndPoint(ip, port);
            return new IPEndPoint(IPAddress.Loopback, port);
        }

        return new IPEndPoint(IPAddress.Any, 2222);
    }

    private static EndPoint ParseEndPointOrDefault(string? value, EndPoint fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
            return fallback;
        int lastColon = value.LastIndexOf(':');
        if (lastColon > 0 &&
            IPAddress.TryParse(value[..lastColon].Trim('[', ']'), out var ip) &&
            int.TryParse(value[(lastColon + 1)..], out int port))
        {
            return new IPEndPoint(ip, port);
        }
        return fallback;
    }
}

internal sealed class OpenSshStdioSession : ISshSession
{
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
    public ChannelReader<SshWindowSize>? WindowChanges { get; }
    public bool EmulatedPty => false;
    public SshPublicKey? PublicKey => null;
    public SshContext Context { get; }
    public string? Subsystem => null;
    public int? ExitCode { get; private set; }

    public OpenSshStdioSession(
        Stream inputStream,
        Stream outputStream,
        Stream errorStream,
        string user,
        EndPoint remoteEndPoint,
        EndPoint localEndPoint,
        IReadOnlyList<string> command,
        string rawCommand,
        IReadOnlyDictionary<string, string> environment,
        SshPty? pty,
        ChannelReader<SshWindowSize>? windowChanges,
        SshContext context)
    {
        InputStream = inputStream;
        OutputStream = outputStream;
        ErrorStream = errorStream;
        User = user;
        RemoteEndPoint = remoteEndPoint;
        LocalEndPoint = localEndPoint;
        Command = command;
        RawCommand = rawCommand;
        Environment = environment;
        Pty = pty;
        WindowChanges = windowChanges;
        Context = context;
    }

    public Task ExitAsync(int exitCode, CancellationToken cancellationToken = default)
    {
        ExitCode ??= exitCode;
        return Task.CompletedTask;
    }

    public void Exit(int exitCode) => ExitCode ??= exitCode;

    public async Task CloseAsync(CancellationToken cancellationToken = default)
    {
        await OutputStream.FlushAsync(cancellationToken).ConfigureAwait(false);
        await ErrorStream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        InputStream.Dispose();
        OutputStream.Dispose();
        ErrorStream.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await InputStream.DisposeAsync().ConfigureAwait(false);
        await OutputStream.DisposeAsync().ConfigureAwait(false);
        await ErrorStream.DisposeAsync().ConfigureAwait(false);
    }
}

internal sealed class OpenSshBrokerSession : ISshSession
{
    private readonly NetworkStream _net;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly Channel<byte[]> _stdinChannel = Channel.CreateUnbounded<byte[]>();
    private readonly Channel<SshWindowSize>? _windowChannel;
    private bool _exitSent;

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
    public string? Subsystem { get; }
    public int? ExitCode { get; private set; }

    public OpenSshBrokerSession(
        NetworkStream net,
        string user,
        EndPoint remoteEndPoint,
        EndPoint localEndPoint,
        IReadOnlyList<string> command,
        string rawCommand,
        IReadOnlyDictionary<string, string> environment,
        SshPty? pty,
        SshPublicKey? publicKey,
        SshContext context,
        string? subsystem)
    {
        _net = net;
        User = user;
        RemoteEndPoint = remoteEndPoint;
        LocalEndPoint = localEndPoint;
        Command = command;
        RawCommand = rawCommand;
        Environment = environment;
        Pty = pty;
        PublicKey = publicKey;
        Context = context;
        Subsystem = subsystem;

        if (pty is not null)
            _windowChannel = Channel.CreateUnbounded<SshWindowSize>();

        InputStream = new ChannelReadStream(_stdinChannel.Reader);
        OutputStream = new FramedWriteStream(this, OpenSshBridgeProtocol.FrameType.StdoutData);
        ErrorStream = new FramedWriteStream(this, OpenSshBridgeProtocol.FrameType.StderrData);
    }

    internal async Task PumpIncomingFramesAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var frame = await OpenSshBridgeProtocol.ReadFrameAsync(_net, ct).ConfigureAwait(false);
                if (frame is null)
                    break;

                switch (frame.Value.Type)
                {
                    case OpenSshBridgeProtocol.FrameType.StdinData:
                        await _stdinChannel.Writer.WriteAsync(frame.Value.Payload, ct).ConfigureAwait(false);
                        break;
                    case OpenSshBridgeProtocol.FrameType.StdinEof:
                        _stdinChannel.Writer.TryComplete();
                        break;
                    case OpenSshBridgeProtocol.FrameType.WindowSize when frame.Value.Payload.Length >= 8:
                        int w = BinaryPrimitives.ReadInt32BigEndian(frame.Value.Payload.AsSpan(0, 4));
                        int h = BinaryPrimitives.ReadInt32BigEndian(frame.Value.Payload.AsSpan(4, 4));
                        _windowChannel?.Writer.TryWrite(new SshWindowSize(w, h));
                        break;
                }
            }
        }
        finally
        {
            _stdinChannel.Writer.TryComplete();
            _windowChannel?.Writer.TryComplete();
        }
    }

    internal async Task SendFrameAsync(OpenSshBridgeProtocol.FrameType type, ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await OpenSshBridgeProtocol.WriteFrameAsync(_net, type, data, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task ExitAsync(int exitCode, CancellationToken cancellationToken = default)
    {
        ExitCode ??= exitCode;
        if (_exitSent) return;
        _exitSent = true;
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await OpenSshBridgeProtocol.WriteExitAsync(_net, exitCode, cancellationToken).ConfigureAwait(false);
        }
        catch { }
        finally
        {
            _writeLock.Release();
        }
    }

    public void Exit(int exitCode) => ExitAsync(exitCode).GetAwaiter().GetResult();

    public Task CloseAsync(CancellationToken cancellationToken = default)
    {
        _stdinChannel.Writer.TryComplete();
        _windowChannel?.Writer.TryComplete();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _writeLock.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        _writeLock.Dispose();
        return ValueTask.CompletedTask;
    }

    private sealed class FramedWriteStream(OpenSshBrokerSession owner, OpenSshBridgeProtocol.FrameType frameType) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) =>
            WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override void Write(ReadOnlySpan<byte> buffer) =>
            WriteAsync(buffer.ToArray()).AsTask().GetAwaiter().GetResult();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            buffer.IsEmpty ? ValueTask.CompletedTask : new ValueTask(owner.SendFrameAsync(frameType, buffer, cancellationToken));
    }
}

internal sealed class ChannelReadStream(ChannelReader<byte[]> reader) : Stream
{
    private byte[]? _current;
    private int _offset;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty) return 0;

        while (_current is null || _offset >= _current.Length)
        {
            if (!await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                return 0;
            if (reader.TryRead(out var next))
            {
                _current = next;
                _offset = 0;
            }
        }

        int toCopy = Math.Min(buffer.Length, _current.Length - _offset);
        _current.AsSpan(_offset, toCopy).CopyTo(buffer.Span);
        _offset += toCopy;
        return toCopy;
    }
}

/// <summary>
/// Client-side bridge invoked by OpenSSH <c>sshd ForceCommand</c> to forward a live SSH session
/// to a long-running <see cref="WishServer"/> using <see cref="OpenSshTransportMode.BrokerDaemon"/>.
/// </summary>
public static partial class OpenSshBridgeClient
{
    public static async Task<int> RunAsync(string endpoint, CancellationToken cancellationToken = default)
    {
        using var socket = await ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
        await using var net = new NetworkStream(socket, ownsSocket: true);

        var env = OpenSshTransport.ReadProcessEnvironment();
        var (remoteEp, localEp) = OpenSshTransport.ParseSshConnection(env);
        var size = OpenSshTransport.GetCurrentWindowSize(env);
        bool hasPty = !Console.IsOutputRedirected ||
                      !string.IsNullOrEmpty(env.GetValueOrDefault("SSH_TTY")) ||
                      string.Equals(env.GetValueOrDefault("WISH_FORCE_PTY"), "1", StringComparison.Ordinal);

        var hello = new OpenSshBridgeHello
        {
            User = env.GetValueOrDefault("USER") ?? env.GetValueOrDefault("LOGNAME") ?? Environment.UserName,
            RawCommand = env.GetValueOrDefault("SSH_ORIGINAL_COMMAND") ?? string.Empty,
            RemoteAddress = remoteEp.ToString() ?? "127.0.0.1:0",
            LocalAddress = localEp.ToString() ?? "127.0.0.1:22",
            HasPty = hasPty,
            Term = env.GetValueOrDefault("TERM") ?? "xterm-256color",
            Width = size.Width,
            Height = size.Height,
            Environment = env,
            PublicKeyLine = env.GetValueOrDefault("WISH_PUBLIC_KEY"),
        };

        var helloBytes = JsonSerializer.SerializeToUtf8Bytes(hello, OpenSshBridgeJsonContext.Default.OpenSshBridgeHello);
        await OpenSshBridgeProtocol.WriteFrameAsync(net, OpenSshBridgeProtocol.FrameType.Hello, helloBytes, cancellationToken).ConfigureAwait(false);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var rawPty = hasPty && !Console.IsInputRedirected ? RawPtyGuard.TryEnter() : null;
        using PosixSignalRegistration? sigwinch = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? null
            : PosixSignalRegistration.Create(PosixSignal.SIGWINCH, ctx =>
            {
                var updated = OpenSshTransport.GetCurrentWindowSize(env);
                var buf = new byte[8];
                BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(0, 4), updated.Width);
                BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(4, 4), updated.Height);
                _ = OpenSshBridgeProtocol.WriteFrameAsync(net, OpenSshBridgeProtocol.FrameType.WindowSize, buf, CancellationToken.None);
            });

        var stdin = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? Console.OpenStandardInput()
            : new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle((nint)0, ownsHandle: false), FileAccess.Read, bufferSize: 1, isAsync: false);
        var stdout = Console.OpenStandardOutput();
        var stderr = Console.OpenStandardError();

        var pumpIn = Task.Run(async () =>
        {
            var buf = new byte[4096];
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    int n = await stdin.ReadAsync(buf, cts.Token).ConfigureAwait(false);
                    if (n <= 0)
                    {
                        await OpenSshBridgeProtocol.WriteFrameAsync(net, OpenSshBridgeProtocol.FrameType.StdinEof, ReadOnlyMemory<byte>.Empty, CancellationToken.None).ConfigureAwait(false);
                        break;
                    }
                    await OpenSshBridgeProtocol.WriteFrameAsync(net, OpenSshBridgeProtocol.FrameType.StdinData, buf.AsMemory(0, n), cts.Token).ConfigureAwait(false);
                }
            }
            catch { }
        }, CancellationToken.None);

        int exitCode = 0;
        while (!cts.IsCancellationRequested)
        {
            var frame = await OpenSshBridgeProtocol.ReadFrameAsync(net, cts.Token).ConfigureAwait(false);
            if (frame is null) break;

            switch (frame.Value.Type)
            {
                case OpenSshBridgeProtocol.FrameType.StdoutData:
                    await stdout.WriteAsync(frame.Value.Payload, cts.Token).ConfigureAwait(false);
                    await stdout.FlushAsync(cts.Token).ConfigureAwait(false);
                    break;
                case OpenSshBridgeProtocol.FrameType.StderrData:
                    await stderr.WriteAsync(frame.Value.Payload, cts.Token).ConfigureAwait(false);
                    await stderr.FlushAsync(cts.Token).ConfigureAwait(false);
                    break;
                case OpenSshBridgeProtocol.FrameType.Exit:
                    if (frame.Value.Payload.Length >= 4)
                        exitCode = BinaryPrimitives.ReadInt32BigEndian(frame.Value.Payload);
                    await cts.CancelAsync().ConfigureAwait(false);
                    break;
            }
        }

        _ = pumpIn;
        return exitCode;
    }

    internal sealed partial class RawPtyGuard : IDisposable
    {
        private readonly byte[] _origTermios;
        private bool _disposed;

        private RawPtyGuard(byte[] origTermios) => _origTermios = origTermios;

        public static RawPtyGuard? TryEnter()
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || Console.IsInputRedirected)
                return null;

            try
            {
                byte[] orig = new byte[128];
                if (tcgetattr(0, orig) != 0)
                    return null;

                byte[] raw = (byte[])orig.Clone();
                cfmakeraw(raw);
                if (tcsetattr(0, 0 /* TCSANOW */, raw) != 0)
                    return null;

                return new RawPtyGuard(orig);
            }
            catch
            {
                return null;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { tcsetattr(0, 0 /* TCSANOW */, _origTermios); } catch { }
        }

        [DllImport("libc", SetLastError = true)]
        private static extern int tcgetattr(int fd, [Out] byte[] termios);

        [DllImport("libc", SetLastError = true)]
        private static extern void cfmakeraw([In, Out] byte[] termios);

        [DllImport("libc", SetLastError = true)]
        private static extern int tcsetattr(int fd, int optionalActions, [In] byte[] termios);
    }

    private static async Task<Socket> ConnectAsync(string endpoint, CancellationToken ct)
    {
        if (endpoint.StartsWith("unix://", StringComparison.OrdinalIgnoreCase))
        {
            var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await sock.ConnectAsync(new UnixDomainSocketEndPoint(endpoint["unix://".Length..]), ct).ConfigureAwait(false);
            return sock;
        }

        var ep = OpenSshTransport.ParseTcpEndPoint(endpoint);
        var tcp = new Socket(ep.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        await tcp.ConnectAsync(ep, ct).ConfigureAwait(false);
        return tcp;
    }
}

internal sealed class OpenSshBridgeHello
{
    public string User { get; set; } = string.Empty;
    public string RawCommand { get; set; } = string.Empty;
    public string RemoteAddress { get; set; } = string.Empty;
    public string LocalAddress { get; set; } = string.Empty;
    public string? ClientVersion { get; set; }
    public bool HasPty { get; set; }
    public string? Term { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public string? PublicKeyLine { get; set; }
    public string? Subsystem { get; set; }
    public Dictionary<string, string> Environment { get; set; } = [];
}

[JsonSerializable(typeof(OpenSshBridgeHello))]
internal sealed partial class OpenSshBridgeJsonContext : JsonSerializerContext;

internal static class OpenSshBridgeProtocol
{
    public enum FrameType : byte
    {
        Hello = 1,
        StdinData = 2,
        StdinEof = 3,
        StdoutData = 4,
        StderrData = 5,
        WindowSize = 6,
        Exit = 7,
    }

    public readonly record struct Frame(FrameType Type, byte[] Payload);

    public static async Task WriteFrameAsync(Stream stream, FrameType type, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        var header = new byte[5];
        header[0] = (byte)type;
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1, 4), payload.Length);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        if (!payload.IsEmpty)
            await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static Task WriteExitAsync(Stream stream, int exitCode, CancellationToken ct)
    {
        var buf = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(buf, exitCode);
        return WriteFrameAsync(stream, FrameType.Exit, buf, ct);
    }

    public static async Task<Frame?> ReadFrameAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[5];
        int read = await ReadExactAsync(stream, header, ct).ConfigureAwait(false);
        if (read == 0) return null;
        if (read < 5) throw new EndOfStreamException("Incomplete bridge frame header.");

        var type = (FrameType)header[0];
        int len = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1, 4));
        if (len < 0 || len > 16 * 1024 * 1024)
            throw new InvalidDataException($"Invalid bridge frame length: {len}");

        var payload = len == 0 ? [] : new byte[len];
        if (len > 0)
        {
            int n = await ReadExactAsync(stream, payload, ct).ConfigureAwait(false);
            if (n < len) throw new EndOfStreamException("Incomplete bridge frame payload.");
        }

        return new Frame(type, payload);
    }

    private static async Task<int> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(total), ct).ConfigureAwait(false);
            if (n == 0) return total;
            total += n;
        }
        return total;
    }
}
