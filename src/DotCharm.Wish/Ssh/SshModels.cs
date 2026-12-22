using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace DotCharm.Wish.Ssh;

/// <summary>
/// Terminal dimensions for an SSH PTY session.
/// </summary>
public readonly record struct SshWindowSize(
    int Width,
    int Height,
    int PixelWidth = 0,
    int PixelHeight = 0);

/// <summary>
/// Pseudo-terminal configuration requested by an SSH client.
/// </summary>
public sealed record SshPty(string Term, SshWindowSize Window);

/// <summary>
/// Represents an SSH public key (e.g. ssh-ed25519, ssh-rsa, ecdsa-sha2-nistp256).
/// </summary>
public sealed class SshPublicKey : IEquatable<SshPublicKey>
{
    public string Type { get; }
    public byte[] KeyBytes { get; }
    public string? Comment { get; }
    public string? RawLine { get; }

    public SshPublicKey(string type, byte[] keyBytes, string? comment = null, string? rawLine = null)
    {
        Type = type ?? throw new ArgumentNullException(nameof(type));
        KeyBytes = keyBytes ?? throw new ArgumentNullException(nameof(keyBytes));
        Comment = comment;
        RawLine = rawLine;
    }

    /// <summary>
    /// Computes the SHA-256 fingerprint in OpenSSH format (e.g. <c>SHA256:...</c>).
    /// </summary>
    public string FingerprintSha256()
    {
        var hash = SHA256.HashData(KeyBytes);
        return "SHA256:" + Convert.ToBase64String(hash).TrimEnd('=');
    }

    /// <summary>
    /// Returns the canonical OpenSSH authorized_keys representation.
    /// </summary>
    public string ToAuthorizedKeyString()
    {
        var b64 = Convert.ToBase64String(KeyBytes);
        return string.IsNullOrWhiteSpace(Comment) ? $"{Type} {b64}" : $"{Type} {b64} {Comment}";
    }

    public bool Equals(SshPublicKey? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;
        return Type == other.Type && KeyBytes.AsSpan().SequenceEqual(other.KeyBytes);
    }

    public override bool Equals(object? obj) => Equals(obj as SshPublicKey);

    public override int GetHashCode()
    {
        var hc = new HashCode();
        hc.Add(Type);
        hc.AddBytes(KeyBytes);
        return hc.ToHashCode();
    }

    public static bool KeysEqual(SshPublicKey? a, SshPublicKey? b)
    {
        if (a is null || b is null) return false;
        return a.Equals(b);
    }

    /// <summary>
    /// Parses a single line from an OpenSSH <c>authorized_keys</c> file.
    /// </summary>
    public static bool TryParseAuthorizedKey(string line, out SshPublicKey? key, out string? options)
    {
        key = null;
        options = null;

        if (string.IsNullOrWhiteSpace(line))
            return false;

        var trimmed = line.Trim();
        if (trimmed.StartsWith('#'))
            return false;

        // OpenSSH authorized_keys format: [options] keytype base64-key [comment]
        // Key types start with ssh- or ecdsa- or sk-
        var tokens = SplitAuthorizedKeyTokens(trimmed);
        int typeIndex = -1;
        for (int i = 0; i < tokens.Count; i++)
        {
            if (IsKnownKeyType(tokens[i]))
            {
                typeIndex = i;
                break;
            }
        }

        if (typeIndex < 0 || typeIndex + 1 >= tokens.Count)
            return false;

        if (typeIndex > 0)
            options = string.Join(' ', tokens.Take(typeIndex));

        var keyType = tokens[typeIndex];
        byte[] keyBytes;
        try
        {
            keyBytes = Convert.FromBase64String(tokens[typeIndex + 1]);
        }
        catch (FormatException)
        {
            return false;
        }

        string? comment = typeIndex + 2 < tokens.Count
            ? string.Join(' ', tokens.Skip(typeIndex + 2))
            : null;

        key = new SshPublicKey(keyType, keyBytes, comment, trimmed);
        return true;
    }

    private static bool IsKnownKeyType(string token) =>
        token.StartsWith("ssh-", StringComparison.Ordinal) ||
        token.StartsWith("ecdsa-sha2-", StringComparison.Ordinal) ||
        token.StartsWith("sk-", StringComparison.Ordinal);

    private static List<string> SplitAuthorizedKeyTokens(string line)
    {
        var result = new List<string>();
        var sb = new StringBuilder();
        bool inQuotes = false;
        bool escaped = false;

        foreach (char c in line)
        {
            if (escaped)
            {
                sb.Append(c);
                escaped = false;
                continue;
            }
            if (c == '\\' && inQuotes)
            {
                escaped = true;
                continue;
            }
            if (c == '"')
            {
                inQuotes = !inQuotes;
                sb.Append(c);
                continue;
            }
            if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (sb.Length > 0)
                {
                    result.Add(sb.ToString());
                    sb.Clear();
                }
                continue;
            }
            sb.Append(c);
        }

        if (sb.Length > 0)
            result.Add(sb.ToString());

        return result;
    }
}

/// <summary>
/// Parsed OpenSSH user certificate (<c>*-cert-v01@openssh.com</c>) for TrustedUserCAKeys validation.
/// </summary>
public sealed class SshCertificate
{
    public SshPublicKey PublicKey { get; }
    public string KeyType => PublicKey.Type;
    public ulong Serial { get; init; }
    public uint CertType { get; init; }
    public string KeyId { get; init; } = string.Empty;
    public IReadOnlyList<string> ValidPrincipals { get; init; } = [];
    public ulong ValidAfter { get; init; }
    public ulong ValidBefore { get; init; }
    public byte[] SignatureKeyBlob { get; init; } = [];

    public SshCertificate(SshPublicKey publicKey)
    {
        PublicKey = publicKey ?? throw new ArgumentNullException(nameof(publicKey));
    }

    public bool IsCertificate => PublicKey.Type.EndsWith("-cert-v01@openssh.com", StringComparison.Ordinal);

    /// <summary>
    /// Parses the wire-format OpenSSH certificate fields from <paramref name="key"/>.
    /// </summary>
    public static bool TryParse(SshPublicKey key, out SshCertificate? cert)
    {
        cert = null;
        if (!key.Type.EndsWith("-cert-v01@openssh.com", StringComparison.Ordinal))
            return false;

        try
        {
            var reader = new SshWireReader(key.KeyBytes);
            var wireType = reader.ReadString();
            if (wireType != key.Type)
                return false;

            _ = reader.ReadBytes(); // nonce

            // Skip key-type-specific public key material
            switch (key.Type)
            {
                case "ssh-ed25519-cert-v01@openssh.com":
                    _ = reader.ReadBytes(); // pk
                    break;
                case "ssh-rsa-cert-v01@openssh.com":
                    _ = reader.ReadBytes(); // e
                    _ = reader.ReadBytes(); // n
                    break;
                case var t when t.StartsWith("ecdsa-sha2-", StringComparison.Ordinal):
                    _ = reader.ReadBytes(); // curve
                    _ = reader.ReadBytes(); // Q
                    break;
                default:
                    return false;
            }

            ulong serial = reader.ReadUInt64();
            uint certType = reader.ReadUInt32();
            string keyId = reader.ReadString();
            byte[] principalsBlob = reader.ReadBytes();
            var principals = ReadStringList(principalsBlob);
            ulong validAfter = reader.ReadUInt64();
            ulong validBefore = reader.ReadUInt64();
            _ = reader.ReadBytes(); // critical options
            _ = reader.ReadBytes(); // extensions
            _ = reader.ReadBytes(); // reserved
            byte[] sigKeyBlob = reader.ReadBytes();

            cert = new SshCertificate(key)
            {
                Serial = serial,
                CertType = certType,
                KeyId = keyId,
                ValidPrincipals = principals,
                ValidAfter = validAfter,
                ValidBefore = validBefore,
                SignatureKeyBlob = sigKeyBlob,
            };
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool CheckCert(string principal, SshPublicKey caKey, DateTimeOffset? now = null)
    {
        if (CertType != 1) // SSH_CERT_TYPE_USER
            return false;

        if (!SignatureKeyBlob.AsSpan().SequenceEqual(caKey.KeyBytes))
            return false;

        var ts = (ulong)(now ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
        if (ts < ValidAfter || (ValidBefore != ulong.MaxValue && ts > ValidBefore))
            return false;

        if (ValidPrincipals.Count > 0 && !ValidPrincipals.Contains(principal, StringComparer.Ordinal))
            return false;

        return true;
    }

    private static List<string> ReadStringList(byte[] blob)
    {
        var list = new List<string>();
        var r = new SshWireReader(blob);
        while (r.Remaining > 0)
            list.Add(r.ReadString());
        return list;
    }

    private ref struct SshWireReader(ReadOnlySpan<byte> data)
    {
        private ReadOnlySpan<byte> _data = data;

        public readonly int Remaining => _data.Length;

        public uint ReadUInt32()
        {
            if (_data.Length < 4) throw new EndOfStreamException();
            uint v = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(_data);
            _data = _data[4..];
            return v;
        }

        public ulong ReadUInt64()
        {
            if (_data.Length < 8) throw new EndOfStreamException();
            ulong v = System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(_data);
            _data = _data[8..];
            return v;
        }

        public byte[] ReadBytes()
        {
            int len = checked((int)ReadUInt32());
            if (_data.Length < len) throw new EndOfStreamException();
            var slice = _data[..len].ToArray();
            _data = _data[len..];
            return slice;
        }

        public string ReadString() => Encoding.UTF8.GetString(ReadBytes());
    }
}

/// <summary>
/// Per-connection metadata and cancellation context for an SSH session.
/// </summary>
public sealed class SshContext
{
    public string SessionId { get; init; } = Guid.NewGuid().ToString("N");
    public string User { get; init; } = string.Empty;
    public string ClientVersion { get; init; } = "SSH-2.0-OpenSSH";
    public string ServerVersion { get; init; } = "SSH-2.0-DotCharm.Wish";
    public EndPoint RemoteEndPoint { get; init; } = new IPEndPoint(IPAddress.Loopback, 0);
    public EndPoint LocalEndPoint { get; init; } = new IPEndPoint(IPAddress.Loopback, 22);
    public CancellationToken CancellationToken { get; init; }
    public ConcurrentDictionary<string, object?> Items { get; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Represents an active SSH session with streaming I/O, PTY metadata, environment, and lifecycle controls.
/// </summary>
public interface ISshSession : IAsyncDisposable, IDisposable
{
    Stream InputStream { get; }
    Stream OutputStream { get; }
    Stream ErrorStream { get; }
    string User { get; }
    EndPoint RemoteEndPoint { get; }
    EndPoint LocalEndPoint { get; }
    IReadOnlyList<string> Command { get; }
    string RawCommand { get; }
    IReadOnlyDictionary<string, string> Environment { get; }
    SshPty? Pty { get; }
    ChannelReader<SshWindowSize>? WindowChanges { get; }
    bool EmulatedPty { get; }
    SshPublicKey? PublicKey { get; }
    SshContext Context { get; }
    string? Subsystem { get; }
    int? ExitCode { get; }

    Task ExitAsync(int exitCode, CancellationToken cancellationToken = default);
    void Exit(int exitCode);
    Task CloseAsync(CancellationToken cancellationToken = default);
}
