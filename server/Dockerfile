# Agent Support image. Build from the repo root:
#   docker build -f server/Dockerfile --build-arg BUILD_SHA=$(git rev-parse HEAD) -t agent-support .
# A release adds --build-arg BUILD_VERSION=1.2.3 (.github/workflows/release.yml); without it the build is 0.1.0-dev.
# One image, two services: the service (health, version, the about page, the demo and the ticket engine, which migrates its
# schema at boot when DATABASE_URL is set), and with AGENT_SUPPORT_ROLE=bot the Ticket Bot (the Discord gateway and the
# relay, talking to the service's bot routes). Shape from agent-blog's server/Dockerfile.

# ===== Build =====
# global.json pins 10.0.100 with rollForward latestFeature, so any .NET 10 SDK image builds it.
# The SDK runs on the builder's platform and compiles for the target one (linux/amd64 or linux/arm64), so a
# multi-platform release needs no emulated compile. A plain `docker build` targets the machine it runs on.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /src

COPY global.json ./
COPY server/Directory.Build.props server/
COPY server/AgentSupport.Api/AgentSupport.Api.csproj server/AgentSupport.Api/
COPY server/AgentSupport.Core/AgentSupport.Core.csproj server/AgentSupport.Core/
COPY server/AgentSupport.Client/AgentSupport.Client.csproj server/AgentSupport.Client/
COPY server/AgentSupport.Discord/AgentSupport.Discord.csproj server/AgentSupport.Discord/
RUN dotnet restore server/AgentSupport.Api/AgentSupport.Api.csproj -a ${TARGETARCH:-amd64}

COPY server/AgentSupport.Api/ server/AgentSupport.Api/
COPY server/AgentSupport.Core/ server/AgentSupport.Core/
COPY server/AgentSupport.Client/ server/AgentSupport.Client/
COPY server/AgentSupport.Discord/ server/AgentSupport.Discord/
# The commit the image is built from, and a release's version (from its tag); /version names both. CI passes the
# commit, the release workflow both.
ARG BUILD_SHA=
ARG BUILD_VERSION=
RUN dotnet publish server/AgentSupport.Api/AgentSupport.Api.csproj -c Release -o /app/publish --no-restore \
    -a ${TARGETARCH:-amd64} --self-contained false -p:UseAppHost=false -p:SUPPORT_BUILD_SHA=${BUILD_SHA} \
    -p:SUPPORT_VERSION=${BUILD_VERSION}

# ===== Runtime =====
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
# Npgsql probes for GSSAPI; without these libraries it logs an error on every new connection (agent-blog's image does the same).
RUN apt-get update && apt-get install -y --no-install-recommends libkrb5-3 libgssapi-krb5-2 \
    && rm -rf /var/lib/apt/lists/*
COPY --from=build /app/publish .
# The licence travels with the image: the PolyForm text with its Required Notice, and the OCI licence label.
COPY LICENSE /app/LICENSE
LABEL org.opencontainers.image.licenses="PolyForm-Noncommercial-1.0.0"

# The base image's non-root user.
USER $APP_UID

# Listens on 8080; a platform that sets PORT (Railway) overrides it (Program.cs).
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080

ENTRYPOINT ["dotnet", "AgentSupport.Api.dll"]
