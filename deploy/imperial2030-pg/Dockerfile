# Multi-arch game server image for PostgreSQL (supports both linux/amd64 locally and linux/arm64 for
# AWS Graviton t4g.small). Cross-compiles on the host CPU via $BUILDPLATFORM for fast builds.
#
# Local (amd64):
#   docker build -f deploy/imperial2030-pg/Dockerfile -t imperial2030-pg-app .
# AWS t4g.small (arm64):
#   docker build --platform linux/arm64 -f deploy/imperial2030-pg/Dockerfile -t imperial2030-pg-app .

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /src

COPY Shared/Imperial2030.Shared.csproj Shared/
COPY Client/Imperial2030.Client.csproj Client/
COPY Server/Imperial2030.Server.csproj Server/
RUN dotnet restore Server/Imperial2030.Server.csproj

COPY Shared/ Shared/
COPY Client/ Client/
COPY Server/ Server/
RUN RID=$([ "$TARGETARCH" = "arm64" ] && echo "linux-arm64" || echo "linux-x64") \
 && echo "Publishing self-contained server for RID=$RID (TARGETARCH=$TARGETARCH)" \
 && dotnet publish Server/Imperial2030.Server.csproj -c Release -r "$RID" --self-contained -o /out \
 && mkdir -p /stage-dirs/app/logs /stage-dirs/home-app/.aspnet/DataProtection-Keys

FROM mcr.microsoft.com/dotnet/runtime-deps:10.0
WORKDIR /app
COPY --from=build /out ./

# Copy pre-created writable directories owned by app:app so the final stage has zero RUN commands
# (eliminates QEMU emulation when cross-building linux/arm64 on x64 hosts).
COPY --from=build --chown=app:app /stage-dirs/app /app
COPY --from=build --chown=app:app /stage-dirs/home-app /home/app

USER app

ENV ASPNETCORE_URLS=http://+:8080 \
    LOG_DIRECTORY=/app/logs

EXPOSE 8080
ENTRYPOINT ["./Imperial2030.Server"]
