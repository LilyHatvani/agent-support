# Agent Support image. Build from the repo root:
#   docker build -f server/Dockerfile --build-arg BUILD_SHA=$(git rev-parse HEAD) -t agent-support .
# One process: in AS0 a hello-world service answering /healthz and /version. Shape from agent-blog's server/Dockerfile.

# ===== Build =====
# global.json pins 10.0.100 with rollForward latestFeature, so any .NET 10 SDK image builds it.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY global.json ./
COPY server/Directory.Build.props server/
COPY server/AgentSupport.Api/AgentSupport.Api.csproj server/AgentSupport.Api/
RUN dotnet restore server/AgentSupport.Api/AgentSupport.Api.csproj

COPY server/AgentSupport.Api/ server/AgentSupport.Api/
# The commit the image is built from; /version names it. CI and the release workflow pass it.
ARG BUILD_SHA=
RUN dotnet publish server/AgentSupport.Api/AgentSupport.Api.csproj -c Release -o /app/publish --no-restore \
    -p:UseAppHost=false -p:SUPPORT_BUILD_SHA=${BUILD_SHA}

# ===== Runtime =====
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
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
