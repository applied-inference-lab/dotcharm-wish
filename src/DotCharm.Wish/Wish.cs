using System.Diagnostics;
using System.Globalization;
using System.Text;
using DotCharm.Wish.Ssh;

namespace DotCharm.Wish;

/// <summary>
/// Core Wish server factory and streaming session output/command helpers.
/// </summary>
public static class Wish
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Creates a new <see cref="WishServer"/> with the provided options.
    /// Ensures a default host key is present if none was configured.
    /// </summary>
    public static WishServer NewServer(params WishServerOption[] options)
    {
        var server = new WishServer();
        foreach (var opt in options)
            server.SetOption(opt);

        if (server.HostKeys.Count == 0)
            server.AddHostKey(SshKeygen.GenerateHostKeyPem());

        return server;
    }

    public static void Print(ISshSession session, params object?[] values) =>
        WriteRaw(session.OutputStream, string.Concat(values.Select(FormatValue)));

    public static void Printf(ISshSession session, string format, params object?[] args) =>
        WriteRaw(session.OutputStream, string.Format(CultureInfo.InvariantCulture, format, args));

    public static void Println(ISshSession session, params object?[] values) =>
        WriteRaw(session.OutputStream, JoinWithSpaces(values) + (session.Pty is not null ? "\r\n" : "\n"));

    public static int WriteString(ISshSession session, string value)
    {
        var bytes = Utf8NoBom.GetBytes(value);
        session.OutputStream.Write(bytes, 0, bytes.Length);
        session.OutputStream.Flush();
        return bytes.Length;
    }

    public static Task<int> WriteStringAsync(ISshSession session, string value, CancellationToken ct = default) =>
        WriteRawAsync(session.OutputStream, value, ct);

    public static void Error(ISshSession session, params object?[] values) =>
        WriteRaw(session.ErrorStream, string.Concat(values.Select(FormatValue)));

    public static void Errorf(ISshSession session, string format, params object?[] args) =>
        WriteRaw(session.ErrorStream, string.Format(CultureInfo.InvariantCulture, format, args));

    public static void Errorln(ISshSession session, params object?[] values) =>
        WriteRaw(session.ErrorStream, JoinWithSpaces(values) + (session.Pty is not null ? "\r\n" : "\n"));

    public static void Fatal(ISshSession session, params object?[] values)
    {
        Error(session, values);
        session.Exit(1);
        session.CloseAsync().GetAwaiter().GetResult();
    }

    public static void Fatalf(ISshSession session, string format, params object?[] args)
    {
        Errorf(session, format, args);
        session.Exit(1);
        session.CloseAsync().GetAwaiter().GetResult();
    }

    public static void Fatalln(ISshSession session, params object?[] values)
    {
        Errorln(session, values);
        Errorf(session, "\r");
        session.Exit(1);
        session.CloseAsync().GetAwaiter().GetResult();
    }

    public static Task ErrorlnAsync(ISshSession session, params object?[] values) =>
        WriteRawAsync(session.ErrorStream, JoinWithSpaces(values) + (session.Pty is not null ? "\r\n" : "\n"));

    public static async Task FatalAsync(ISshSession session, params object?[] values)
    {
        await WriteRawAsync(session.ErrorStream, string.Concat(values.Select(FormatValue))).ConfigureAwait(false);
        await session.ExitAsync(1).ConfigureAwait(false);
        await session.CloseAsync().ConfigureAwait(false);
    }

    public static async Task FatallnAsync(ISshSession session, params object?[] values)
    {
        await WriteRawAsync(session.ErrorStream, JoinWithSpaces(values) + "\n\r").ConfigureAwait(false);
        await session.ExitAsync(1).ConfigureAwait(false);
        await session.CloseAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Creates a <see cref="WishCommand"/> wired to the given SSH session's stdio streams.
    /// </summary>
    public static WishCommand Command(ISshSession session, string name, params string[] args) =>
        CommandContext(session.Context.CancellationToken, session, name, args);

    /// <summary>
    /// Creates a <see cref="WishCommand"/> wired to the given SSH session and cancellation token.
    /// </summary>
    public static WishCommand CommandContext(CancellationToken cancellationToken, ISshSession session, string name, params string[] args) =>
        new(session, name, args, cancellationToken);

    private static string FormatValue(object? v) =>
        v switch
        {
            null => string.Empty,
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => v.ToString() ?? string.Empty
        };

    private static string JoinWithSpaces(object?[] values) =>
        string.Join(' ', values.Select(FormatValue));

    private static void WriteRaw(Stream stream, string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var bytes = Utf8NoBom.GetBytes(text);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush();
    }

    private static async Task<int> WriteRawAsync(Stream stream, string text, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var bytes = Utf8NoBom.GetBytes(text);
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
        return bytes.Length;
    }
}

/// <summary>
/// Wraps an external <see cref="Process"/> so it streams stdio to and from an <see cref="ISshSession"/>.
/// </summary>
public sealed class WishCommand
{
    private readonly ISshSession _session;
    private readonly ProcessStartInfo _psi;
    private readonly CancellationToken _ct;
    private Stream? _stdin;
    private Stream? _stdout;
    private Stream? _stderr;

    internal WishCommand(ISshSession session, string name, string[] args, CancellationToken ct)
    {
        _session = session;
        _ct = ct;
        _psi = new ProcessStartInfo
        {
            FileName = name,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
            _psi.ArgumentList.Add(arg);

        foreach (var kv in session.Environment)
            _psi.Environment[kv.Key] = kv.Value;

        if (session.Pty is { } pty && !string.IsNullOrEmpty(pty.Term))
            _psi.Environment["TERM"] = pty.Term;
    }

    public void SetEnv(IEnumerable<string> envPairs)
    {
        _psi.Environment.Clear();
        foreach (var pair in envPairs)
        {
            int idx = pair.IndexOf('=');
            if (idx > 0)
                _psi.Environment[pair[..idx]] = pair[(idx + 1)..];
        }
    }

    public IDictionary<string, string?> Environ() => _psi.Environment;

    public void SetDir(string dir) => _psi.WorkingDirectory = dir;

    public void SetStdin(Stream stdin) => _stdin = stdin;
    public void SetStdout(Stream stdout) => _stdout = stdout;
    public void SetStderr(Stream stderr) => _stderr = stderr;

    public int Run() => RunAsync().GetAwaiter().GetResult();

    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_ct, cancellationToken);
        using var proc = new Process { StartInfo = _psi, EnableRaisingEvents = true };

        if (!proc.Start())
            throw new InvalidOperationException($"Failed to start process '{_psi.FileName}'.");

        var stdinStream = _stdin ?? _session.InputStream;
        var stdoutStream = _stdout ?? _session.OutputStream;
        var stderrStream = _stderr ?? _session.ErrorStream;

        var copyIn = Task.Run(async () =>
        {
            try
            {
                await stdinStream.CopyToAsync(proc.StandardInput.BaseStream, linked.Token).ConfigureAwait(false);
                proc.StandardInput.Close();
            }
            catch
            {
                // Input stream closed or cancelled
            }
        }, CancellationToken.None);

        var copyOut = proc.StandardOutput.BaseStream.CopyToAsync(stdoutStream, linked.Token);
        var copyErr = proc.StandardError.BaseStream.CopyToAsync(stderrStream, linked.Token);

        await Task.WhenAll(
            proc.WaitForExitAsync(linked.Token),
            copyOut,
            copyErr
        ).ConfigureAwait(false);

        await stdoutStream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        await stderrStream.FlushAsync(CancellationToken.None).ConfigureAwait(false);

        // Do not block indefinitely on stdin if process exited first
        _ = copyIn;
        return proc.ExitCode;
    }
}
