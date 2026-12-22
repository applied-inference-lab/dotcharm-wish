FROM mcr.microsoft.com/dotnet/sdk:11.0

RUN apt-get update && apt-get install -y --no-install-recommends \
    openssh-server \
    openssh-client \
    git \
    python3 \
    && rm -rf /var/lib/apt/lists/*

RUN mkdir -p /var/run/sshd /root/.ssh && chmod 700 /root/.ssh

# Generate a test client keypair and authorize it for root
RUN ssh-keygen -t ed25519 -N "" -f /root/.ssh/id_ed25519 && \
    cp /root/.ssh/id_ed25519.pub /root/.ssh/authorized_keys && \
    chmod 600 /root/.ssh/authorized_keys

WORKDIR /src
COPY . .

RUN dotnet restore DotCharm.Wish.slnx && \
    dotnet build DotCharm.Wish.slnx --configuration Release --no-restore && \
    dotnet publish samples/SimpleSample/SimpleSample.csproj -c Release -o /app/simple --no-build && \
    dotnet publish samples/BubbleTeaSample/BubbleTeaSample.csproj -c Release -o /app/bubbletea --no-build && \
    dotnet publish samples/MultiChatSample/MultiChatSample.csproj -c Release -o /app/multichat --no-build && \
    dotnet publish samples/ScpAndGitSample/ScpAndGitSample.csproj -c Release -o /app/scpgit --no-build

RUN printf '#!/bin/sh\nexec dotnet /app/simple/SimpleSample.dll --ssh-bridge 127.0.0.1:2230\n' > /usr/local/bin/wish-simple-bridge && \
    chmod +x /usr/local/bin/wish-simple-bridge && \
    printf '#!/bin/sh\nexec dotnet /app/bubbletea/BubbleTeaSample.dll --ssh-bridge 127.0.0.1:2231\n' > /usr/local/bin/wish-tui-bridge && \
    chmod +x /usr/local/bin/wish-tui-bridge && \
    printf '#!/bin/sh\nexec dotnet /app/multichat/MultiChatSample.dll --ssh-bridge 127.0.0.1:2232\n' > /usr/local/bin/wish-multichat-bridge && \
    chmod +x /usr/local/bin/wish-multichat-bridge && \
    printf '#!/bin/sh\nexec dotnet /app/scpgit/ScpAndGitSample.dll --ssh-bridge 127.0.0.1:2233\n' > /usr/local/bin/wish-scpgit-bridge && \
    chmod +x /usr/local/bin/wish-scpgit-bridge

RUN echo "Port 2224" >> /etc/ssh/sshd_config && \
    echo "PermitRootLogin yes" >> /etc/ssh/sshd_config && \
    echo "PubkeyAuthentication yes" >> /etc/ssh/sshd_config && \
    echo "PasswordAuthentication no" >> /etc/ssh/sshd_config && \
    echo "ForceCommand /usr/local/bin/wish-simple-bridge" >> /etc/ssh/sshd_config

EXPOSE 2224
CMD ["/usr/sbin/sshd", "-D"]
