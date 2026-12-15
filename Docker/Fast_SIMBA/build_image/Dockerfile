# ifakFAST + SIMBA# 7.5 in one container
#
# The ifakFAST Calc module starts one SIMBA process per SIMBA calculation on demand
# (Adapter_Simba -> ExternalAdapter: Process.Start + TCP on the loopback interface +
# parent PID watch). Therefore SIMBA must live in the same container as ifakFAST.
#
# Build with build.sh in this folder. Prerequisites (NOT part of this repository):
#   1. One "Mediator_*Linux64.tar.gz" (e.g. Mediator_v2.6.0_Linux64.tar.gz) in the same directory
#      as this Dockerfile. build.sh passes its name as build arg MEDIATOR_TARBALL.
#   2. The SIMBA Linux export folder "DockerBin", created by SIMBA's export_for_docker.bat
#      (framework-dependent, linux-x64). build.sh passes it in as the named build context "simba"
#      (--build-context simba=$SIMBA_DOCKERBIN).
#
# Runtime mounts (see ../example_run/docker-compose.yml):
#   /app/Config                          ifakFAST configuration and SIMBA projects
#   /app/Data                            databases, log files, SIMBA calculation states
#   /app/Simba/license_simba7.xml        SIMBA license (required for SIMBA calculations)
#   /app/Simba/assemblyCache7            optional: SIMBA's cache of compiled models
#   /app/Simba/localSettings/config.xml  optional: SIMBA local settings
# If /app/Config contains no AppConfig.xml, entrypoint.sh copies a default configuration into it
# (Dashboard "listen-host" = 0.0.0.0, Calc "simba-location" = /app/Simba/simba).

# SIMBA is framework-dependent on .NET 10 (incl. ASP.NET Core), MediatorCore is self-contained.
FROM mcr.microsoft.com/dotnet/aspnet:10.0

ARG FAST_VERSION=unknown
ARG SIMBA_VERSION=unknown
ARG BUILD_REV=0
LABEL org.opencontainers.image.title="ifakFAST with SIMBA#" \
      org.opencontainers.image.description="ifakFAST (Mediator.Net) with SIMBA# calculations in one container" \
      org.opencontainers.image.vendor="ifak e.V." \
      org.opencontainers.image.version="fast${FAST_VERSION}-simba${SIMBA_VERSION}-rev${BUILD_REV}" \
      org.opencontainers.image.source="https://github.com/ifakFAST/Mediator.Net" \
      eu.ifak.fast.version="${FAST_VERSION}" \
      eu.ifak.simba.version="${SIMBA_VERSION}" \
      eu.ifak.build.revision="${BUILD_REV}"

# tar + certificates for ifakFAST,
# Avalonia (X11, software rendering) + Xvfb + fonts + native runtime deps for SIMBA
# (libgomp1 is needed by the NMath/MKL and CoolProp native libraries).
RUN export DEBIAN_FRONTEND=noninteractive \
    && apt-get update \
    && apt-get install -y --no-install-recommends \
        tar \
        tini \
        ca-certificates \
        xvfb \
        libx11-6 \
        libice6 \
        libsm6 \
        libxext6 \
        libxrender1 \
        libxi6 \
        libxrandr2 \
        libxcursor1 \
        libfontconfig1 \
        fontconfig \
        fonts-liberation \
        libgl1 \
        libgomp1 \
    && update-ca-certificates \
    && rm -rf /var/lib/apt/lists/*

WORKDIR /app

# ifakFAST (the archive name is set by build.sh, the copy in the image is always Mediator_Linux64.tar.gz)
ARG MEDIATOR_TARBALL=Mediator_Linux64.tar.gz
COPY ./${MEDIATOR_TARBALL} /app/Mediator_Linux64.tar.gz
# The example Config/Data from the archive become the defaults for the first start
# (see entrypoint.sh), with the two settings required inside the container.
# The Windows-only comment on the simba-location line (license file next to Run.bat) is replaced
# by one that fits the container. The final grep checks fail the build if the archive's
# AppConfig.xml no longer matches these patterns.
RUN tar -xzf Mediator_Linux64.tar.gz && rm Mediator_Linux64.tar.gz \
    && mkdir -p Defaults && mv Config Data Defaults/ && mkdir Config Data \
    && sed -i -e 's|name="listen-host" value="[^"]*"|name="listen-host" value="0.0.0.0"|' \
              -e 's|name="simba-location" value="[^"]*"|name="simba-location" value="/app/Simba/simba"|' \
              -e '/name="simba-location"/s|<!--.*-->|<!-- SIMBA license file: /app/Simba/license_simba7.xml (mounted from the host) -->|' \
              Defaults/Config/AppConfig.xml \
    && grep -q 'name="listen-host" value="0.0.0.0"' Defaults/Config/AppConfig.xml \
    && grep -q 'name="simba-location" value="/app/Simba/simba"' Defaults/Config/AppConfig.xml \
    && ! grep -q 'Run.bat' Defaults/Config/AppConfig.xml

# SIMBA (from the named build context "simba" = SIMBA's DockerBin folder).
# The apphost "simba" comes from a Windows file system without the executable bit.
COPY --from=simba / /app/Simba/
RUN chmod +x /app/Simba/simba

# DOTNET_ROOT: lets the SIMBA apphost find the shared .NET runtime.
# DISPLAY:     inherited by every SIMBA process started by the Calc module (one shared Xvfb).
# SIMBA_REMOTE_API: SIMBA instances controlled by ifakFAST never start the REST/MCP server;
#              None makes that explicit.
ENV DOTNET_ROOT=/usr/share/dotnet \
    DISPLAY=:99 \
    SIMBA_REMOTE_API=None

COPY ./entrypoint.sh /app/entrypoint.sh
RUN sed -i 's/\r$//' /app/entrypoint.sh && chmod +x /app/entrypoint.sh

VOLUME ["/app/Config", "/app/Data"]

# tini as PID 1: forwards SIGINT to MediatorCore and reaps terminated SIMBA processes
# (no need for 'init: true' / 'docker run --init').
ENTRYPOINT ["/usr/bin/tini", "--", "/app/entrypoint.sh"]

STOPSIGNAL SIGINT

# Expose default Dashboard port
# Note that the "listen-host" setting in AppConfig.xml must be "0.0.0.0" (default config: already set)
EXPOSE 8082
