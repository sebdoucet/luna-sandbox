# Stage 1: Compile pure C# .NET 10 NativeAOT terminal-bridge + luna-signal single binary (with native Linux PTY)
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS bridge-builder

ARG TARGETARCH
ARG DEBIAN_FRONTEND=noninteractive
RUN apt-get update && apt-get install -y --no-install-recommends clang zlib1g-dev \
    && rm -rf /var/lib/apt/lists/*

WORKDIR /src/terminal-bridge
COPY terminal-bridge/LunaTerminalBridge.csproj ./
COPY terminal-bridge/*.cs ./
RUN RID="linux-x64"; \
    if [ "$TARGETARCH" = "arm64" ]; then RID="linux-arm64"; fi; \
    dotnet publish LunaTerminalBridge.csproj \
      -c Release -r "$RID" -p:PublishAot=true -o /bridge-out --nologo

# Stage 2: Luna Sandbox Base Image
# Every user toolchain (git, node, dotnet, python) is genuinely optional — terminal-bridge is a self-contained NativeAOT binary.
FROM ubuntu:24.04

ARG DEBIAN_FRONTEND=noninteractive
ARG SANDBOX_UID=1000
ARG SANDBOX_GID=1000
ARG ENABLE_GIT=true
ARG ENABLE_NODE=true
ARG ENABLE_DOTNET=false
ARG ENABLE_PYTHON=false

# Base runtime utilities (no Node.js or .NET runtime required for terminal-bridge)
RUN apt-get update && apt-get install -y --no-install-recommends \
    ca-certificates \
    curl \
    gnupg \
    util-linux \
    bash \
    jq \
    && rm -rf /var/lib/apt/lists/*

# Optional: Git
RUN if [ "$ENABLE_GIT" = "true" ]; then \
      apt-get update && apt-get install -y --no-install-recommends git openssh-client \
      && rm -rf /var/lib/apt/lists/*; \
    fi

# Optional: Node.js 22 LTS
RUN if [ "$ENABLE_NODE" = "true" ]; then \
      curl -fsSL https://deb.nodesource.com/setup_22.x | bash - \
      && apt-get update && apt-get install -y --no-install-recommends nodejs \
      && rm -rf /var/lib/apt/lists/*; \
    fi

# Optional: .NET 10 SDK (+ libicu74 for full globalization support)
RUN if [ "$ENABLE_DOTNET" = "true" ]; then \
      apt-get update && apt-get install -y --no-install-recommends libicu74 \
      && rm -rf /var/lib/apt/lists/* \
      && curl -fsSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh \
      && bash /tmp/dotnet-install.sh --channel 10.0 --install-dir /usr/local/dotnet \
      && ln -s /usr/local/dotnet/dotnet /usr/local/bin/dotnet \
      && rm -f /tmp/dotnet-install.sh; \
    fi

# Optional: Python 3
RUN if [ "$ENABLE_PYTHON" = "true" ]; then \
      apt-get update && apt-get install -y --no-install-recommends python3 python3-pip python3-venv \
      && rm -rf /var/lib/apt/lists/*; \
    fi

# Remove default Ubuntu 24.04 `ubuntu` user (UID 1000) so `sandbox` matches host UID/GID 1000
RUN userdel -r ubuntu 2>/dev/null || true \
    && groupdel ubuntu 2>/dev/null || true \
    && (getent group "${SANDBOX_GID}" >/dev/null || groupadd -g "${SANDBOX_GID}" sandbox) \
    && useradd -m -u "${SANDBOX_UID}" -g "${SANDBOX_GID}" -s /bin/bash sandbox \
    && mkdir -p /workspace \
        /luna-worktrees \
        /opt/luna-terminal-bridge \
        /home/sandbox/.gemini \
        /home/sandbox/.config \
        /home/sandbox/.local/bin \
        /home/sandbox/.local/share \
        /home/sandbox/.local/state \
    && chown -R "${SANDBOX_UID}:${SANDBOX_GID}" /workspace /luna-worktrees /opt/luna-terminal-bridge /home/sandbox

COPY --from=bridge-builder /bridge-out/luna-terminal-bridge /opt/luna-terminal-bridge/luna-terminal-bridge
RUN chmod +x /opt/luna-terminal-bridge/luna-terminal-bridge \
    && ln -sf /opt/luna-terminal-bridge/luna-terminal-bridge /usr/local/bin/luna-signal \
    && chown -R "${SANDBOX_UID}:${SANDBOX_GID}" /opt/luna-terminal-bridge

ENV LUNA_SANDBOX=true \
    HOME=/home/sandbox \
    XDG_CONFIG_HOME=/home/sandbox/.config \
    XDG_DATA_HOME=/home/sandbox/.local/share \
    XDG_STATE_HOME=/home/sandbox/.local/state \
    DOTNET_ROOT=/usr/local/dotnet \
    PATH="/usr/local/dotnet:/home/sandbox/.local/bin:${PATH}" \
    TERM=xterm-256color \
    LUNA_BRIDGE_PORT=7681 \
    LUNA_WORKSPACE_DIR=/workspace \
    LUNA_WORKTREES_DIR=/luna-worktrees \
    LUNA_DEFAULT_CLI=bash

USER sandbox
WORKDIR /workspace

EXPOSE 7681

CMD ["/opt/luna-terminal-bridge/luna-terminal-bridge"]
