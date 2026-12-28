# Antigravity CLI Facet
# Extends the Luna Sandbox base image with Google Antigravity CLI (`agy`) installed for `sandbox`.
ARG BASE_IMAGE=luna-sandbox-base:latest
FROM ${BASE_IMAGE}

ARG AGY_INSTALL_CMD="curl -fsSL https://antigravity.google/cli/install.sh | bash"

USER sandbox

RUN if [ -n "$AGY_INSTALL_CMD" ]; then \
      bash -lc "$AGY_INSTALL_CMD"; \
    fi

ENV PATH="/home/sandbox/.local/bin:${PATH}" \
    LUNA_AI_FACET=antigravity \
    LUNA_DEFAULT_CLI="agy --mode=auto --dangerously-skip-permissions" \
    LUNA_DEFAULT_CLI_ARGS="--mode=auto --dangerously-skip-permissions"
