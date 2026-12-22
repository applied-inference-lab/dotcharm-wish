# DotCharm.Wish

A **.NET 11** feature-for-feature port of [Charmbracelet's Wish](https://github.com/charmbracelet/wish) library — build SSH applications and serve interactive `DotCharm.BubbleTea` TUIs over SSH with composable middleware and a pluggable SSH transport layer.

Built on the **DotCharm** ecosystem:
- [`DotCharm.Harmonica`](https://www.nuget.org/packages/DotCharm.Harmonica) — damped harmonic springs & physics animations
- [`DotCharm.Lipgloss`](https://www.nuget.org/packages/DotCharm.Lipgloss) — declarative terminal styling & layout
- [`DotCharm.BubbleTea`](https://www.nuget.org/packages/DotCharm.BubbleTea) — Elm-architecture TUI runtime
- [`DotCharm.Bubbles`](https://www.nuget.org/packages/DotCharm.Bubbles) — reusable TUI components
- [`DotCharm.Huh`](https://www.nuget.org/packages/DotCharm.Huh) — interactive terminal forms & prompts

## Features

- **Pluggable SSH Transport (`ISshTransport` / `ISshSession`)**:
  - `OpenSshTransport` supporting both **Stdio/ForceCommand** mode (invoked directly by OpenSSH `sshd`) and **BrokerDaemon** mode (single long-lived .NET `WishServer` handling concurrent `sshd` sessions over Unix domain sockets or TCP via `OpenSshBridgeClient`).
  - `TestSession` / `InMemorySshSession` for fast, deterministic unit testing without a network socket.
- **Full Middleware Suite** (1:1 parity with `charmbracelet/wish`):
  - `BubbleTeaMiddleware` — serves `DotCharm.BubbleTea.Program` over SSH with `MakeOptions`, `ColorProfile` detection, `WindowSizeMsg` live resize forwarding, and `SuspendMsg` → `ResumeMsg` filtering.
  - `LoggingMiddleware` — plain & structured (`Microsoft.Extensions.Logging.ILogger`) connection/disconnection logging.
  - `AccessControlMiddleware` — command allowlisting.
  - `ActiveTermMiddleware` — requires an active PTY.
  - `RateLimiterMiddleware` — LRU-backed per-IP token bucket rate limiter.
  - `RecoverMiddleware` — catches unhandled exceptions in middleware chains & handlers.
  - `ElapsedMiddleware` — prints session duration on disconnect.
  - `CommentMiddleware` — prints a trailing comment on disconnect.
  - `GitMiddleware` — serves `git-receive-pack`, `git-upload-pack`, and `git-upload-archive` with `IGitHooks`.
  - `ScpMiddleware` — full SCP wire protocol (`scp -f` / `scp -t`, `-r`, `-p`) with `FileSystemScpHandler`.
- **Streaming I/O & Subprocesses**:
  - `Wish.Print` / `Printf` / `Println` / `WriteString` / `Error` / `Fatal` / `Command` (`WishCommand` streaming stdio to/from `ISshSession`).

## Quick Start

```csharp
using DotCharm.Wish;
using DotCharm.Wish.Middleware;
using DotCharm.Wish.Ssh;

if (args is ["--ssh-bridge", var endpoint, ..])
    return await OpenSshBridgeClient.RunAsync(endpoint);

await using var server = Wish.NewServer(
    WishOptions.WithAddress("127.0.0.1:2230"),
    WishOptions.WithBanner("Welcome to DotCharm.Wish!\r\n"),
    WishOptions.WithMiddleware(
        next => async session =>
        {
            Wish.Println(session, $"Hello, {session.User}!");
            await next(session);
        },
        ActiveTermMiddleware.Middleware(),
        LoggingMiddleware.Middleware()));

await server.ListenAndServeAsync();
```

See [docs/FEATURE_PARITY.md](docs/FEATURE_PARITY.md) for the complete architecture & parity matrix.

## Try It Live with Docker & OpenSSH

You can spin up a self-contained OpenSSH + .NET 11 test container (`docker/Dockerfile`) to interact with `BubbleTeaSample` over a real SSH connection:

```bash
# Build the test image
docker build -t dotcharm-wish-test -f docker/Dockerfile .

# Start sshd (port 2224) + BubbleTeaSample in BrokerDaemon mode
docker run -d --name wish-demo -p 2224:2224 dotcharm-wish-test bash -c \
  "sed -i 's|wish-simple-bridge|wish-tui-bridge|' /etc/ssh/sshd_config && /usr/sbin/sshd && dotnet /app/bubbletea/BubbleTeaSample.dll 127.0.0.1:2231"

# Connect over real OpenSSH with a PTY
docker exec -it wish-demo ssh -tt -o StrictHostKeyChecking=no -p 2224 root@127.0.0.1
```

Press **`Space`** to bounce the Harmonica spring animation and **`q`** to quit. When finished:

```bash
docker rm -f wish-demo
```

To run the automated end-to-end Docker verification suite (`SimpleSample` with/without PTY, `BubbleTeaSample`, `scp`, and `git clone` over OpenSSH):

```bash
docker run --rm -i dotcharm-wish-test bash -s < docker/verify.sh
```
