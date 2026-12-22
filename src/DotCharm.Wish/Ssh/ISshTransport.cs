using System.Text;

namespace DotCharm.Wish.Ssh;

/// <summary>
/// Pluggable SSH server transport surface (e.g. OpenSSH ForceCommand/Broker, In-Memory TestSession, or custom SSH2 stacks).
/// </summary>
public interface ISshTransport : IAsyncDisposable
{
    System.Net.EndPoint? BoundEndPoint { get; }
    Task StartAsync(WishServer server, CancellationToken cancellationToken = default);
    Task StopAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Generates and loads SSH host keys (Ed25519 by default) without requiring external tools.
/// </summary>
public static class SshKeygen
{
    /// <summary>
    /// Ensures an Ed25519 private key file exists at <paramref name="path"/> and returns its PEM contents.
    /// Uses <c>ssh-keygen</c> when available and falls back to managed PKCS#8 PEM generation.
    /// </summary>
    public static byte[] EnsureHostKey(string path)
    {
        if (File.Exists(path))
            return File.ReadAllBytes(path);

        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        if (TryGenerateWithOpenSshKeygen(path))
            return File.ReadAllBytes(path);

        var pem = GenerateEcdsaHostKeyPem();
        File.WriteAllBytes(path, pem);
        return pem;
    }

    /// <summary>
    /// Generates an in-memory PEM host key.
    /// </summary>
    public static byte[] GenerateHostKeyPem() => GenerateEcdsaHostKeyPem();

    private static bool TryGenerateWithOpenSshKeygen(string path)
    {
        try
        {
            using var proc = new System.Diagnostics.Process
            {
                StartInfo = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "ssh-keygen",
                    ArgumentList = { "-t", "ed25519", "-N", "", "-f", path, "-q" },
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                }
            };
            if (!proc.Start())
                return false;
            proc.WaitForExit(5000);
            return proc.ExitCode == 0 && File.Exists(path);
        }
        catch
        {
            return false;
        }
    }

    private static byte[] GenerateEcdsaHostKeyPem()
    {
        using var ecdsa = System.Security.Cryptography.ECDsa.Create(
            System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var pem = ecdsa.ExportPkcs8PrivateKeyPem();
        return Encoding.UTF8.GetBytes(pem);
    }
}
