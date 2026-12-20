# Dockhand MCP server: built and pushed by deploy/mcp/push-image.ps1, deployed with deploy/mcp/docker-compose.yml.
# Build from the repository root: docker build -f src/DockhandCLI.Mcp/Dockerfile .
# Configuration and secrets are supplied at run time (environment variables), never baked in.

FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src

# Project files first, so the restore layer is reused until a package reference changes.
COPY global.json nuget.config Directory.Build.props Directory.Packages.props ./
COPY src/DockhandCLI.Core/DockhandCLI.Core.csproj src/DockhandCLI.Core/
COPY src/DockhandCLI.Infrastructure/DockhandCLI.Infrastructure.csproj src/DockhandCLI.Infrastructure/
COPY src/DockhandCLI.Mcp/DockhandCLI.Mcp.csproj src/DockhandCLI.Mcp/
RUN dotnet restore src/DockhandCLI.Mcp/DockhandCLI.Mcp.csproj

COPY src/DockhandCLI.Core/ src/DockhandCLI.Core/
COPY src/DockhandCLI.Infrastructure/ src/DockhandCLI.Infrastructure/
COPY src/DockhandCLI.Mcp/ src/DockhandCLI.Mcp/
RUN dotnet publish src/DockhandCLI.Mcp/DockhandCLI.Mcp.csproj \
    --configuration Release --no-restore --output /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS runtime

# curl is only for the HEALTHCHECK below.
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/*

# /data/db: the SQLite database (OAuth clients and grants, and each connection's encrypted Dockhand token).
# /data/dataprotection-keys: the key ring those tokens are encrypted with. Mount a volume on /data (see
# docker-compose.yml): without the key ring the stored tokens can't be read and every connection must sign in again.
RUN mkdir -p /data/db /data/dataprotection-keys && chown -R $APP_UID /data
ENV ConnectionStrings__Database="Data Source=/data/db/dockhand-mcp.db"
ENV DataProtection__KeyRingPath=/data/dataprotection-keys

WORKDIR /app
COPY --from=build /app/publish .

# The non-root user that ships with the .NET images.
USER $APP_UID

ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080

# The container sits behind a TLS-terminating reverse proxy. This makes ASP.NET Core honour X-Forwarded-Proto/-For,
# so cookies are marked Secure and the sign-in rate limit sees the user's address rather than the proxy's. It trusts
# any proxy, so only publish the port to the proxy, not to the internet.
ENV ASPNETCORE_FORWARDEDHEADERS_ENABLED=true

# Liveness only (/alive): readiness (/health) also checks Dockhand, and a Dockhand outage should not get this
# container restarted.
HEALTHCHECK --interval=30s --timeout=5s --start-period=30s --retries=3 \
    CMD curl -fsS http://localhost:8080/alive || exit 1

ENTRYPOINT ["dotnet", "DockhandCLI.Mcp.dll"]
