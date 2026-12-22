# DotCharm.Wish — Architecture & Feature Parity Plan

## 1. Design Principles

1. **Streaming-First I/O**: All session output (`Wish.Print*`, `Wish.Error*`, `BubbleTeaMiddleware`, `ScpMiddleware`, `GitMiddleware`, `WishCommand`) writes directly to `ISshSession.OutputStream` / `ErrorStream` and reads from `InputStream`, never calling `Console.Write` for session rendering.
2. **Pluggable SSH Surface (`ISshTransport`)**: Because .NET lacks a single standard in-process SSH2 server library with the maturity of Go's `golang.org/x/crypto/ssh`, `DotCharm.Wish` decouples the Wish server and middleware pipeline from the SSH transport via `ISshTransport` and `ISshSession`.
3. **First-Class OpenSSH Integration**: `OpenSshTransport` ships out of the box with two modes:
   - `OpenSshTransportMode.StdioSession`: Direct `sshd ForceCommand` / `Subsystem` execution over raw stdio streams with `SIGWINCH` resize tracking.
   - `OpenSshTransportMode.BrokerDaemon`: Long-lived `WishServer` listening on a Unix domain socket or TCP endpoint, with `OpenSshBridgeClient` (`--ssh-bridge <endpoint>`) forwarding live `sshd` sessions so multi-session state (`MultiChat`, `TokenBucketRateLimiter`, `Logging`) is shared in one process.

## 2. Feature Parity Matrix (`charmbracelet/wish` v2 → `DotCharm.Wish`)

| Go `wish` Package / Feature | `DotCharm.Wish` Equivalent | Status |
|---|---|---|
| `wish.NewServer`, `ssh.Server` | `Wish.NewServer`, `WishServer` | Complete |
| `wish.WithAddress`, `WithVersion`, `WithBanner`, `WithBannerHandler` | `WishOptions.WithAddress`, `WithVersion`, `WithBanner`, `WithBannerHandler` | Complete |
| `wish.WithMiddleware` (last-to-first execution) | `WishOptions.WithMiddleware` | Complete |
| `wish.WithHostKeyPath`, `WithHostKeyPEM` | `WishOptions.WithHostKeyPath`, `WithHostKeyPem`, `SshKeygen` | Complete |
| `wish.WithAuthorizedKeys`, `WithTrustedUserCAKeys` | `WishOptions.WithAuthorizedKeys`, `WithTrustedUserCAKeys`, `SshCertificate` | Complete |
| `wish.WithPublicKeyAuth`, `WithPasswordAuth`, `WithKeyboardInteractiveAuth` | `WishOptions.WithPublicKeyAuth`, `WithPasswordAuth`, `WithKeyboardInteractiveAuth` | Complete |
| `wish.WithIdleTimeout`, `WithMaxTimeout`, `WithSubsystem` | `WishOptions.WithIdleTimeout`, `WithMaxTimeout`, `WithSubsystem` | Complete |
| `wish.Print*`, `Error*`, `Fatal*`, `WriteString` | `Wish.Print*`, `Error*`, `Fatal*`, `WriteString*` | Complete |
| `wish.Command`, `CommandContext`, `Cmd` | `Wish.Command`, `CommandContext`, `WishCommand` | Complete |
| `wish/accesscontrol` | `AccessControlMiddleware` | Complete |
| `wish/activeterm` | `ActiveTermMiddleware` | Complete |
| `wish/bubbletea` (`Middleware`, `MiddlewareWithProgramHandler`, `MakeOptions`) | `BubbleTeaMiddleware` | Complete |
| `wish/comment` | `CommentMiddleware` | Complete |
| `wish/elapsed` | `ElapsedMiddleware` | Complete |
| `wish/logging` (`Middleware`, `StructuredMiddleware`) | `LoggingMiddleware` | Complete |
| `wish/ratelimiter` (LRU + token bucket) | `RateLimiterMiddleware`, `TokenBucketRateLimiter` | Complete |
| `wish/recover` | `RecoverMiddleware` | Complete |
| `wish/git` (`git-receive-pack`, `git-upload-pack`, `git-upload-archive`, `Hooks`) | `GitMiddleware`, `IGitHooks`, `GitAccessLevel` | Complete |
| `wish/scp` (`scp -f`, `scp -t`, `-r`, `-p`, `FileEntry`, `DirEntry`) | `ScpMiddleware`, `FileSystemScpHandler` | Complete |
| `wish/testsession` | `TestSession`, `InMemorySshSession` | Complete |

## 3. Distribution & CI/CD (`applied-inference-lab`)

- **Repository**: `https://github.com/applied-inference-lab/dotcharm-wish`
- **NuGet Package**: `DotCharm.Wish` (`net11.0`, AOT-compatible, trimmable, SourceLink + `.snupkg` symbols)
- **CI**: `.github/workflows/ci.yml` (Ubuntu + Windows build, test, pack)
- **Release**: `.github/workflows/release.yml` (tag `v*` → NuGet Trusted Publishing OIDC + GitHub Release)
