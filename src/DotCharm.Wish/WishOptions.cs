using DotCharm.Wish.Ssh;

namespace DotCharm.Wish;

/// <summary>
/// Option factories for configuring <see cref="WishServer"/>, matching Charmbracelet's <c>wish.With*</c> API.
/// </summary>
public static class WishOptions
{
    public static WishServerOption WithAddress(string address) =>
        s => s.Address = address;

    public static WishServerOption WithVersion(string version) =>
        s => s.Version = version;

    public static WishServerOption WithBanner(string banner) =>
        s => s.Banner = banner;

    public static WishServerOption WithBannerHandler(BannerHandler handler) =>
        s => s.BannerHandler = handler;

    /// <summary>
    /// Composes the provided middlewares from first to last (the last one executes first, matching Go's Wish).
    /// </summary>
    public static WishServerOption WithMiddleware(params WishMiddleware[] middlewares) =>
        s =>
        {
            SshHandler h = static _ => Task.CompletedTask;
            foreach (var mw in middlewares)
                h = mw(h);
            s.Handler = h;
        };

    public static WishServerOption WithHostKeyPath(string path) =>
        s => s.AddHostKey(SshKeygen.EnsureHostKey(path));

    public static WishServerOption WithHostKeyPem(byte[] pem) =>
        s => s.AddHostKey(pem);

    public static WishServerOption WithPublicKeyAuth(PublicKeyAuthHandler handler) =>
        s => s.PublicKeyHandler = handler;

    public static WishServerOption WithPasswordAuth(PasswordAuthHandler handler) =>
        s => s.PasswordHandler = handler;

    public static WishServerOption WithKeyboardInteractiveAuth(KeyboardInteractiveAuthHandler handler) =>
        s => s.KeyboardInteractiveHandler = handler;

    public static WishServerOption WithAuthorizedKeys(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"authorized_keys file not found: {path}", path);

        return WithPublicKeyAuth((_, key) => IsAuthorized(path, k => SshPublicKey.KeysEqual(key, k)));
    }

    public static WishServerOption WithTrustedUserCAKeys(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"TrustedUserCAKeys file not found: {path}", path);

        return WithPublicKeyAuth((ctx, key) =>
        {
            if (!SshCertificate.TryParse(key, out var cert) || cert is null)
                return false;

            return IsAuthorized(path, caKey => cert.CheckCert(ctx.User, caKey));
        });
    }

    public static WishServerOption WithIdleTimeout(TimeSpan timeout) =>
        s => s.IdleTimeout = timeout;

    public static WishServerOption WithMaxTimeout(TimeSpan timeout) =>
        s => s.MaxTimeout = timeout;

    public static WishServerOption WithSubsystem(string name, SubsystemHandler handler) =>
        s => s.SubsystemHandlers[name] = handler;

    public static WishServerOption WithTransport(ISshTransport transport) =>
        s => s.Transport = transport;

    private static bool IsAuthorized(string path, Func<SshPublicKey, bool> checker)
    {
        try
        {
            foreach (var line in File.ReadLines(path))
            {
                if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith('#'))
                    continue;

                if (!SshPublicKey.TryParseAuthorizedKey(line, out var parsed, out _) || parsed is null)
                    return false;

                if (checker(parsed))
                    return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }
}
