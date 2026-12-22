#!/usr/bin/env bash
set -euo pipefail

/usr/sbin/sshd

dotnet /app/simple/SimpleSample.dll 127.0.0.1:2230 >/tmp/simple.log 2>&1 &
SIMPLE_PID=$!
sleep 1

echo "=== 1. SimpleSample (No PTY -> ActiveTermMiddleware) ==="
NO_PTY_OUT=$(ssh -T -o StrictHostKeyChecking=no -p 2224 root@127.0.0.1 </dev/null 2>&1 || true)
echo "$NO_PTY_OUT"
echo "$NO_PTY_OUT" | grep -q "Requires an active PTY"

echo "=== 2. SimpleSample (With PTY via BrokerDaemon) ==="

PTY_OUT=$(python3 - <<'PY'
import pty, os, select, time, subprocess
master, slave = pty.openpty()
p = subprocess.Popen(
    ["ssh", "-tt", "-o", "StrictHostKeyChecking=no", "-p", "2224", "root@127.0.0.1"],
    stdin=slave, stdout=slave, stderr=slave, close_fds=True
)
os.close(slave)
out = bytearray()
end = time.time() + 5
while time.time() < end:
    r, _, _ = select.select([master], [], [], 0.2)
    if master in r:
        try:
            chunk = os.read(master, 4096)
            if not chunk:
                break
            out.extend(chunk)
        except OSError:
            break
    if p.poll() is not None:
        break
os.close(master)
p.wait(timeout=5)
print(out.decode("utf-8", errors="replace"))
PY
)
echo "$PTY_OUT"
echo "$PTY_OUT" | grep -q "Hello, root!"
echo "$PTY_OUT" | grep -q "elapsed time:"
echo "$PTY_OUT" | grep -q "See you next time!"
kill "$SIMPLE_PID" 2>/dev/null || true

echo "=== 3. BubbleTeaSample (Interactive TUI over real OpenSSH PTY) ==="
sed -i 's|wish-simple-bridge|wish-tui-bridge|' /etc/ssh/sshd_config
pkill -HUP sshd || true

dotnet /app/bubbletea/BubbleTeaSample.dll 127.0.0.1:2231 >/tmp/tui.log 2>&1 &
TUI_PID=$!
sleep 1

python3 - <<'PY'
import pty, os, select, time, subprocess, fcntl, termios, struct
master, slave = pty.openpty()
fcntl.ioctl(slave, termios.TIOCSWINSZ, struct.pack("HHHH", 24, 80, 0, 0))
p = subprocess.Popen(
    ["ssh", "-tt", "-o", "StrictHostKeyChecking=no", "-p", "2224", "root@127.0.0.1"],
    stdin=slave, stdout=slave, stderr=slave, close_fds=True
)
os.close(slave)
out = bytearray()
sent_space = False
sent_q = False
start = time.time()
while time.time() - start < 6:
    r, _, _ = select.select([master], [], [], 0.15)
    if master in r:
        try:
            chunk = os.read(master, 4096)
            if not chunk:
                break
            out.extend(chunk)
        except OSError:
            break
    elapsed = time.time() - start
    if not sent_space and elapsed > 0.8:
        os.write(master, b" ")
        sent_space = True
    if not sent_q and elapsed > 1.4:
        os.write(master, b"q\n")
        sent_q = True
    if p.poll() is not None:
        break
os.close(master)
p.wait(timeout=5)
text = out.decode("utf-8", errors="replace")
with open("/tmp/tui_capture.ansi", "w", encoding="utf-8") as f:
    f.write(text)
assert "DotCharm.Wish" in text, f"Missing title in TUI output: {text!r}"
assert "Harmonica Spring:" in text, f"Missing spring in TUI output: {text!r}"
print("BubbleTea over OpenSSH PTY verified! Captured", len(text), "chars.")
PY
kill "$TUI_PID" 2>/dev/null || true

echo "=== 4. ScpAndGitSample (Real scp & git clone over OpenSSH) ==="
printf '#!/bin/sh\nexec dotnet /app/scpgit/ScpAndGitSample.dll --ssh-bridge 127.0.0.1:2233\n' > /usr/local/bin/wish-scpgit-bridge
chmod +x /usr/local/bin/wish-scpgit-bridge
sed -i 's|wish-tui-bridge|wish-scpgit-bridge|' /etc/ssh/sshd_config
pkill -HUP sshd || true

dotnet /app/scpgit/ScpAndGitSample.dll >/tmp/scpgit.log 2>&1 &
SCPGIT_PID=$!
sleep 1

echo "scp-real-ssh-test" > /tmp/upload.txt
scp -O -o StrictHostKeyChecking=no -P 2224 /tmp/upload.txt root@127.0.0.1:remote.txt
scp -O -o StrictHostKeyChecking=no -P 2224 root@127.0.0.1:remote.txt /tmp/downloaded.txt
grep -q "scp-real-ssh-test" /tmp/downloaded.txt
echo "Real SCP upload + download over OpenSSH verified!"

git clone -c core.sshCommand="ssh -o StrictHostKeyChecking=no -p 2224" ssh://root@127.0.0.1/demo.git /tmp/demo-clone
echo "Real Git clone over OpenSSH verified!"

kill "$SCPGIT_PID" 2>/dev/null || true
echo "ALL DOCKER OPENSSH VERIFICATION CHECKS PASSED!"
