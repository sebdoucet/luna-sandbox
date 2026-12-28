# Generic AI CLI Facet
# Extends the Luna Sandbox base image for any custom or future AI CLI.
ARG BASE_IMAGE=luna-sandbox-base:latest
FROM ${BASE_IMAGE}

ARG CUSTOM_CLI_INSTALL_CMD=""

USER root

RUN if [ -n "$CUSTOM_CLI_INSTALL_CMD" ]; then \
      bash -lc "$CUSTOM_CLI_INSTALL_CMD"; \
    fi

USER sandbox

ENV LUNA_AI_FACET=generic \
    LUNA_DEFAULT_CLI=bash \
    LUNA_DEFAULT_CLI_ARGS=""
