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

### Other Samples in the Container

#### `MultiChatSample` (Multi-user SSH Chat Room)
```bash
docker run -d --name wish-chat -p 2224:2224 dotcharm-wish-test bash -c \
  "sed -i 's|wish-simple-bridge|wish-multichat-bridge|' /etc/ssh/sshd_config && /usr/sbin/sshd && dotnet /app/multichat/MultiChatSample.dll 127.0.0.1:2232"

# Open two terminals and connect with both:
docker exec -it wish-chat ssh -tt -o StrictHostKeyChecking=no -p 2224 root@127.0.0.1
```
Type a message and press **`Enter`** to broadcast to all connected SSH sessions (your own message appears immediately in the alt-screen chat history); press **`Ctrl+C`** to quit. Clean up with `docker rm -f wish-chat`.

> **Tip for `DotCharm.BubbleTea` over SSH**: `StandardRenderer` throttles rapid updates to the configured FPS (`16ms` at 60 FPS). For bursty input or `Enter`-triggered state changes, scheduling a short `Tea.Tick` (e.g. `25ms`, as in `MultiChatSample`) ensures the final frame is flushed immediately.

#### `SimpleSample` (Banner + ActiveTerm + Elapsed + Comment + Logging)
```bash
docker run -d --name wish-simple -p 2224:2224 dotcharm-wish-test bash -c \
  "/usr/sbin/sshd && dotnet /app/simple/SimpleSample.dll 127.0.0.1:2230"

# Connect with a PTY (-tt): prints banner, greeting, elapsed time, and trailing comment
docker exec -it wish-simple ssh -tt -o StrictHostKeyChecking=no -p 2224 root@127.0.0.1

# Connect without a PTY (-T): blocked by ActiveTermMiddleware ("Requires an active PTY")
docker exec -it wish-simple ssh -T -o StrictHostKeyChecking=no -p 2224 root@127.0.0.1

docker rm -f wish-simple
```

#### `ScpAndGitSample` (`ScpMiddleware` + `GitMiddleware` + `RateLimiterMiddleware` + `RecoverMiddleware`)
```bash
# Start sshd + ScpAndGitSample
docker run -d --name wish-scpgit -p 2224:2224 dotcharm-wish-test bash -c \
  "sed -i 's|wish-simple-bridge|wish-scpgit-bridge|' /etc/ssh/sshd_config && /usr/sbin/sshd && dotnet /app/scpgit/ScpAndGitSample.dll"

# Test SCP upload & download (-O uses legacy SCP protocol handled by ScpMiddleware)
docker exec -it wish-scpgit bash -c 'echo "hello from scp" > /tmp/local.txt && scp -O -o StrictHostKeyChecking=no -P 2224 /tmp/local.txt root@127.0.0.1:hello.txt && scp -O -o StrictHostKeyChecking=no -P 2224 root@127.0.0.1:hello.txt /tmp/fetched.txt && cat /tmp/fetched.txt'

# Test Git clone, commit, push, and re-clone over SSH
docker exec -it -e GIT_SSH_COMMAND="ssh -o StrictHostKeyChecking=no -p 2224" wish-scpgit bash -c "git clone ssh://root@127.0.0.1/demo.git /tmp/demo1 && cd /tmp/demo1 && git config user.email demo@example.com && git config user.name Demo && echo '# Hello Wish Git' > README.md && git add README.md && git commit -m 'Initial commit' && git push origin HEAD:master"

docker rm -f wish-scpgit
```

To run the automated end-to-end Docker verification suite (`SimpleSample` with/without PTY, `BubbleTeaSample`, `scp`, and `git clone` over OpenSSH):

```bash
docker run --rm -i dotcharm-wish-test bash -s < docker/verify.sh
```
