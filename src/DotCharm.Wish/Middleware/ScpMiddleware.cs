using System.Globalization;
using System.Text;
using DotCharm.Wish.Ssh;

namespace DotCharm.Wish.Middleware;

public enum ScpOp
{
    None,
    CopyToClient,   // scp -f
    CopyFromClient, // scp -t
}

/// <summary>
/// Parsed SCP server command invocation (<c>scp -t</c> / <c>scp -f</c>).
/// </summary>
public sealed record ScpInfo(
    bool Ok,
    ScpOp Op,
    string Path,
    bool Recursive,
    bool PreserveTimes,
    bool Verbose);

/// <summary>
/// Represents an SCP entry (file or directory).
/// </summary>
public interface IScpEntry
{
    string Path { get; }
    Task WriteAsync(Stream output, CancellationToken cancellationToken = default);
}

public sealed class ScpFileEntry : IScpEntry
{
    public required string Name { get; init; }
    public string Filepath { get; init; } = string.Empty;
    public int Mode { get; init; } = 420; // 0644 octal
    public long Size { get; init; }
    public required Stream Reader { get; init; }
    public DateTimeOffset? Mtime { get; init; }
    public DateTimeOffset? Atime { get; init; }
    public string Path => Filepath;

    public async Task WriteAsync(Stream output, CancellationToken cancellationToken = default)
    {
        if (Mtime.HasValue && Atime.HasValue)
        {
            var tHeader = $"T{Mtime.Value.ToUnixTimeSeconds()} 0 {Atime.Value.ToUnixTimeSeconds()} 0\n";
            await ScpMiddleware.WriteLineAndExpectAckAsync(output, tHeader, cancellationToken).ConfigureAwait(false);
        }

        var modeOctal = Convert.ToString(Mode & 0xFFF, 8).PadLeft(4, '0');
        var header = $"C{modeOctal} {Size} {Name}\n";
        await output.WriteAsync(Encoding.UTF8.GetBytes(header), cancellationToken).ConfigureAwait(false);
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}

public sealed class ScpDirEntry : IScpEntry
{
    private readonly List<IScpEntry> _children = [];

    public required string Name { get; init; }
    public string Filepath { get; init; } = string.Empty;
    public int Mode { get; init; } = 493; // 0755 octal
    public DateTimeOffset? Mtime { get; init; }
    public DateTimeOffset? Atime { get; init; }
    public IReadOnlyList<IScpEntry> Children => _children;
    public string Path => Filepath;

    public void Append(IScpEntry entry) => _children.Add(entry);

    public async Task WriteAsync(Stream output, CancellationToken cancellationToken = default)
    {
        var modeOctal = Convert.ToString(Mode & 0xFFF, 8).PadLeft(4, '0');
        var header = $"D{modeOctal} 0 {Name}\n";
        await output.WriteAsync(Encoding.UTF8.GetBytes(header), cancellationToken).ConfigureAwait(false);
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}

public interface ICopyToClientHandler
{
    Task<IReadOnlyList<string>> GlobAsync(ISshSession session, string pattern, CancellationToken ct = default);
    Task WalkDirAsync(ISshSession session, string root, Func<string, bool, Task> onEntry, CancellationToken ct = default);
    Task<ScpDirEntry> NewDirEntryAsync(ISshSession session, string path, CancellationToken ct = default);
    Task<(ScpFileEntry Entry, Func<ValueTask>? Cleanup)> NewFileEntryAsync(ISshSession session, string path, CancellationToken ct = default);
}

public interface ICopyFromClientHandler
{
    Task MkdirAsync(ISshSession session, ScpDirEntry dir, CancellationToken ct = default);
    Task<long> WriteAsync(ISshSession session, ScpFileEntry file, CancellationToken ct = default);
}

public interface IScpHandler : ICopyToClientHandler, ICopyFromClientHandler;

/// <summary>
/// SCP server middleware supporting <c>scp -f</c> (download) and <c>scp -t</c> (upload),
/// recursive directory copies (<c>-r</c>), and timestamp preservation (<c>-p</c>).
/// </summary>
public static class ScpMiddleware
{
    private static readonly byte[] NullByte = [0];

    public static WishMiddleware Middleware(ICopyToClientHandler? readHandler, ICopyFromClientHandler? writeHandler) =>
        next => async session =>
        {
            var info = GetInfo(session.Command);
            if (!info.Ok)
            {
                await next(session).ConfigureAwait(false);
                return;
            }

            try
            {
                switch (info.Op)
                {
                    case ScpOp.CopyToClient:
                        if (readHandler is null)
                            throw new InvalidOperationException("no handler provided for scp -f");
                        await CopyToClientAsync(session, info, readHandler, session.Context.CancellationToken).ConfigureAwait(false);
                        break;

                    case ScpOp.CopyFromClient:
                        if (writeHandler is null)
                            throw new InvalidOperationException("no handler provided for scp -t");
                        await CopyFromClientAsync(session, info, writeHandler, session.Context.CancellationToken).ConfigureAwait(false);
                        break;
                }
            }
            catch (Exception ex)
            {
                await Wish.FatalAsync(session, ex.Message).ConfigureAwait(false);
            }
        };

    public static ScpInfo GetInfo(IReadOnlyList<string> cmd)
    {
        if (cmd.Count < 2 || !string.Equals(cmd[0], "scp", StringComparison.Ordinal))
            return new ScpInfo(false, ScpOp.None, string.Empty, false, false, false);

        var op = ScpOp.None;
        bool recursive = false;
        bool preserve = false;
        bool verbose = false;
        string? path = null;

        for (int i = 1; i < cmd.Count; i++)
        {
            var arg = cmd[i];
            if (arg.StartsWith('-') && arg.Length > 1)
            {
                foreach (char ch in arg[1..])
                {
                    switch (ch)
                    {
                        case 'f': op = ScpOp.CopyToClient; break;
                        case 't': op = ScpOp.CopyFromClient; break;
                        case 'r': recursive = true; break;
                        case 'p': preserve = true; break;
                        case 'v': verbose = true; break;
                    }
                }
            }
            else
            {
                path = arg;
            }
        }

        if (op == ScpOp.None || string.IsNullOrEmpty(path))
            return new ScpInfo(false, ScpOp.None, string.Empty, false, false, false);

        return new ScpInfo(true, op, path, recursive, preserve, verbose);
    }

    internal static async Task WriteLineAndExpectAckAsync(Stream output, string line, CancellationToken ct)
    {
        await output.WriteAsync(Encoding.UTF8.GetBytes(line), ct).ConfigureAwait(false);
        await output.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task CopyToClientAsync(ISshSession session, ScpInfo info, ICopyToClientHandler handler, CancellationToken ct)
    {
        await ExpectAckAsync(session.InputStream, ct).ConfigureAwait(false);
        var matches = await handler.GlobAsync(session, info.Path, ct).ConfigureAwait(false);

        foreach (var match in matches)
        {
            if (!info.Recursive)
            {
                var (entry, cleanup) = await handler.NewFileEntryAsync(session, match, ct).ConfigureAwait(false);
                try
                {
                    await SendFileAsync(session, entry, info.PreserveTimes, ct).ConfigureAwait(false);
                }
                finally
                {
                    if (cleanup is not null)
                        await cleanup().ConfigureAwait(false);
                }
            }
            else
            {
                var stack = new Stack<string>();
                await handler.WalkDirAsync(session, match, async (path, isDir) =>
                {
                    var normalized = path.Replace('\\', '/');
                    while (stack.Count > 0 && !normalized.StartsWith(stack.Peek() + "/", StringComparison.Ordinal))
                    {
                        stack.Pop();
                        await session.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("E\n"), ct).ConfigureAwait(false);
                        await session.OutputStream.FlushAsync(ct).ConfigureAwait(false);
                        await ExpectAckAsync(session.InputStream, ct).ConfigureAwait(false);
                    }

                    if (isDir)
                    {
                        var dirEntry = await handler.NewDirEntryAsync(session, path, ct).ConfigureAwait(false);
                        await dirEntry.WriteAsync(session.OutputStream, ct).ConfigureAwait(false);
                        await ExpectAckAsync(session.InputStream, ct).ConfigureAwait(false);
                        stack.Push(normalized.TrimEnd('/'));
                    }
                    else
                    {
                        var (entry, cleanup) = await handler.NewFileEntryAsync(session, path, ct).ConfigureAwait(false);
                        try
                        {
                            await SendFileAsync(session, entry, info.PreserveTimes, ct).ConfigureAwait(false);
                        }
                        finally
                        {
                            if (cleanup is not null)
                                await cleanup().ConfigureAwait(false);
                        }
                    }
                }, ct).ConfigureAwait(false);

                while (stack.Count > 0)
                {
                    stack.Pop();
                    await session.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("E\n"), ct).ConfigureAwait(false);
                    await session.OutputStream.FlushAsync(ct).ConfigureAwait(false);
                    await ExpectAckAsync(session.InputStream, ct).ConfigureAwait(false);
                }
            }
        }
    }

    private static async Task SendFileAsync(ISshSession session, ScpFileEntry entry, bool preserveTimes, CancellationToken ct)
    {
        if (preserveTimes && entry.Mtime.HasValue && entry.Atime.HasValue)
        {
            var tHeader = $"T{entry.Mtime.Value.ToUnixTimeSeconds()} 0 {entry.Atime.Value.ToUnixTimeSeconds()} 0\n";
            await session.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(tHeader), ct).ConfigureAwait(false);
            await session.OutputStream.FlushAsync(ct).ConfigureAwait(false);
            await ExpectAckAsync(session.InputStream, ct).ConfigureAwait(false);
        }

        var modeOctal = Convert.ToString(entry.Mode & 0xFFF, 8).PadLeft(4, '0');
        var header = $"C{modeOctal} {entry.Size} {entry.Name}\n";
        await session.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(header), ct).ConfigureAwait(false);
        await session.OutputStream.FlushAsync(ct).ConfigureAwait(false);
        await ExpectAckAsync(session.InputStream, ct).ConfigureAwait(false);

        await CopyExactAsync(entry.Reader, session.OutputStream, entry.Size, ct).ConfigureAwait(false);
        await session.OutputStream.WriteAsync(NullByte, ct).ConfigureAwait(false);
        await session.OutputStream.FlushAsync(ct).ConfigureAwait(false);
        await ExpectAckAsync(session.InputStream, ct).ConfigureAwait(false);
    }

    private static async Task CopyFromClientAsync(ISshSession session, ScpInfo info, ICopyFromClientHandler handler, CancellationToken ct)
    {
        await SendAckAsync(session.OutputStream, ct).ConfigureAwait(false);

        var dirStack = new Stack<string>();
        dirStack.Push(info.Path);

        DateTimeOffset? pendingMtime = null;
        DateTimeOffset? pendingAtime = null;

        while (true)
        {
            var line = await ReadLineAsync(session.InputStream, ct).ConfigureAwait(false);
            if (line is null)
                break;

            if (line.Length == 0)
                continue;

            char code = line[0];
            if (code == 'E')
            {
                if (dirStack.Count > 1)
                    dirStack.Pop();
                await SendAckAsync(session.OutputStream, ct).ConfigureAwait(false);
                continue;
            }

            if (code == 'T')
            {
                // T<mtime> 0 <atime> 0
                var parts = line[1..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 3 &&
                    long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out long mt) &&
                    long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out long at))
                {
                    pendingMtime = DateTimeOffset.FromUnixTimeSeconds(mt);
                    pendingAtime = DateTimeOffset.FromUnixTimeSeconds(at);
                }
                await SendAckAsync(session.OutputStream, ct).ConfigureAwait(false);
                continue;
            }

            if (code == 'D')
            {
                var (mode, _, name) = ParseEntryHeader(line[1..]);
                var target = CombineScpPath(dirStack.Peek(), name);
                var dirEntry = new ScpDirEntry
                {
                    Name = name,
                    Filepath = target,
                    Mode = mode,
                    Mtime = pendingMtime,
                    Atime = pendingAtime,
                };
                pendingMtime = pendingAtime = null;
                await handler.MkdirAsync(session, dirEntry, ct).ConfigureAwait(false);
                dirStack.Push(target);
                await SendAckAsync(session.OutputStream, ct).ConfigureAwait(false);
                continue;
            }

            if (code == 'C')
            {
                var (mode, size, name) = ParseEntryHeader(line[1..]);
                await SendAckAsync(session.OutputStream, ct).ConfigureAwait(false);

                var target = dirStack.Count == 1 && !info.Recursive && !info.Path.EndsWith('/')
                    ? info.Path
                    : CombineScpPath(dirStack.Peek(), name);

                var limited = new LimitedReadStream(session.InputStream, size);
                var fileEntry = new ScpFileEntry
                {
                    Name = name,
                    Filepath = target,
                    Mode = mode,
                    Size = size,
                    Reader = limited,
                    Mtime = pendingMtime,
                    Atime = pendingAtime,
                };
                pendingMtime = pendingAtime = null;

                await handler.WriteAsync(session, fileEntry, ct).ConfigureAwait(false);
                await limited.DrainRemainingAsync(ct).ConfigureAwait(false);
                await ExpectAckAsync(session.InputStream, ct).ConfigureAwait(false);
                await SendAckAsync(session.OutputStream, ct).ConfigureAwait(false);
            }
        }
    }

    private static (int Mode, long Size, string Name) ParseEntryHeader(string rest)
    {
        int firstSpace = rest.IndexOf(' ');
        int secondSpace = rest.IndexOf(' ', firstSpace + 1);
        if (firstSpace < 0 || secondSpace < 0)
            throw new InvalidDataException($"Invalid SCP header: '{rest}'");

        int mode = Convert.ToInt32(rest[..firstSpace], 8);
        long size = long.Parse(rest[(firstSpace + 1)..secondSpace], CultureInfo.InvariantCulture);
        string name = rest[(secondSpace + 1)..];
        return (mode, size, name);
    }

    private static string CombineScpPath(string dir, string name)
    {
        if (string.IsNullOrEmpty(dir) || dir == ".") return name;
        return dir.TrimEnd('/') + "/" + name;
    }

    private static async Task SendAckAsync(Stream output, CancellationToken ct)
    {
        await output.WriteAsync(NullByte, ct).ConfigureAwait(false);
        await output.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task ExpectAckAsync(Stream input, CancellationToken ct)
    {
        var buf = new byte[1];
        int n = await input.ReadAsync(buf, ct).ConfigureAwait(false);
        if (n == 0)
            throw new EndOfStreamException("Unexpected EOF waiting for SCP ack.");
        if (buf[0] != 0)
        {
            var msg = await ReadLineAsync(input, ct).ConfigureAwait(false) ?? $"SCP error code {(int)buf[0]}";
            throw new IOException(msg);
        }
    }

    private static async Task<string?> ReadLineAsync(Stream input, CancellationToken ct)
    {
        var bytes = new List<byte>();
        var buf = new byte[1];
        while (true)
        {
            int n = await input.ReadAsync(buf, ct).ConfigureAwait(false);
            if (n == 0)
                return bytes.Count == 0 ? null : Encoding.UTF8.GetString([.. bytes]);
            if (buf[0] == (byte)'\n')
                return Encoding.UTF8.GetString([.. bytes]);
            bytes.Add(buf[0]);
        }
    }

    private static async Task CopyExactAsync(Stream src, Stream dst, long count, CancellationToken ct)
    {
        var buffer = new byte[Math.Min(81920, Math.Max(1, (int)Math.Min(count, 81920)))];
        long remaining = count;
        while (remaining > 0)
        {
            int toRead = (int)Math.Min(buffer.Length, remaining);
            int n = await src.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
            if (n == 0)
                throw new EndOfStreamException("Unexpected EOF reading file stream.");
            await dst.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            remaining -= n;
        }
    }

    private sealed class LimitedReadStream(Stream inner, long limit) : Stream
    {
        private readonly long _limit = limit;
        private long _remaining = limit;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _limit;
        public override long Position { get => _limit - _remaining; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_remaining <= 0) return 0;
            int toRead = (int)Math.Min(buffer.Length, _remaining);
            int n = await inner.ReadAsync(buffer[..toRead], cancellationToken).ConfigureAwait(false);
            _remaining -= n;
            return n;
        }

        public async Task DrainRemainingAsync(CancellationToken ct)
        {
            if (_remaining <= 0) return;
            var scratch = new byte[4096];
            while (_remaining > 0)
            {
                int n = await ReadAsync(scratch, ct).ConfigureAwait(false);
                if (n == 0) break;
            }
        }
    }
}

/// <summary>
/// Sandboxed local filesystem <see cref="IScpHandler"/> rooted at a specified directory.
/// </summary>
public sealed class FileSystemScpHandler : IScpHandler
{
    private readonly string _root;

    public FileSystemScpHandler(string rootDirectory)
    {
        _root = Path.GetFullPath(rootDirectory);
        Directory.CreateDirectory(_root);
    }

    public Task<IReadOnlyList<string>> GlobAsync(ISshSession session, string pattern, CancellationToken ct = default)
    {
        var full = ResolveSafePath(pattern);
        if (File.Exists(full) || Directory.Exists(full))
            return Task.FromResult<IReadOnlyList<string>>([pattern]);
        return Task.FromResult<IReadOnlyList<string>>([]);
    }

    public async Task WalkDirAsync(ISshSession session, string root, Func<string, bool, Task> onEntry, CancellationToken ct = default)
    {
        var full = ResolveSafePath(root);
        await WalkRecursiveAsync(full, root.TrimEnd('/'), onEntry, ct).ConfigureAwait(false);
    }

    private static async Task WalkRecursiveAsync(string diskPath, string virtualPath, Func<string, bool, Task> onEntry, CancellationToken ct)
    {
        if (Directory.Exists(diskPath))
        {
            await onEntry(virtualPath, true).ConfigureAwait(false);
            foreach (var entry in Directory.EnumerateFileSystemEntries(diskPath).Order(StringComparer.Ordinal))
            {
                var name = Path.GetFileName(entry);
                await WalkRecursiveAsync(entry, virtualPath + "/" + name, onEntry, ct).ConfigureAwait(false);
            }
        }
        else if (File.Exists(diskPath))
        {
            await onEntry(virtualPath, false).ConfigureAwait(false);
        }
    }

    public Task<ScpDirEntry> NewDirEntryAsync(ISshSession session, string path, CancellationToken ct = default)
    {
        var full = ResolveSafePath(path);
        var info = new DirectoryInfo(full);
        return Task.FromResult(new ScpDirEntry
        {
            Name = info.Name,
            Filepath = path,
            Mode = 493, // 0755 octal
            Mtime = info.LastWriteTimeUtc,
            Atime = info.LastAccessTimeUtc,
        });
    }

    public Task<(ScpFileEntry Entry, Func<ValueTask>? Cleanup)> NewFileEntryAsync(ISshSession session, string path, CancellationToken ct = default)
    {
        var full = ResolveSafePath(path);
        var info = new FileInfo(full);
        var fs = File.OpenRead(full);
        var entry = new ScpFileEntry
        {
            Name = info.Name,
            Filepath = path,
            Mode = 420, // 0644 octal
            Size = info.Length,
            Reader = fs,
            Mtime = info.LastWriteTimeUtc,
            Atime = info.LastAccessTimeUtc,
        };
        return Task.FromResult<(ScpFileEntry, Func<ValueTask>?)>((entry, () => fs.DisposeAsync()));
    }

    public Task MkdirAsync(ISshSession session, ScpDirEntry dir, CancellationToken ct = default)
    {
        var full = ResolveSafePath(dir.Filepath);
        Directory.CreateDirectory(full);
        return Task.CompletedTask;
    }

    public async Task<long> WriteAsync(ISshSession session, ScpFileEntry file, CancellationToken ct = default)
    {
        var full = ResolveSafePath(file.Filepath);
        var parent = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);

        await using var fs = File.Create(full);
        await file.Reader.CopyToAsync(fs, ct).ConfigureAwait(false);
        return fs.Length;
    }

    private string ResolveSafePath(string relativePath)
    {
        var trimmed = relativePath.Replace('\\', '/').TrimStart('/');
        var combined = Path.GetFullPath(Path.Combine(_root, trimmed));
        if (!combined.StartsWith(_root, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException($"Path escapes SCP root: {relativePath}");
        return combined;
    }
}
