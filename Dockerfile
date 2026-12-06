# syntax=docker/dockerfile:1
# Configuration API image (Linux, .NET 10, non-root). Build context: repository root.
# The final image is pinned by digest. The sdk (build stage) image is not pinned yet: pin it the same way after pulling it.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Restore first, using only project files, so the layer is cached until a csproj or props file changes.
COPY global.json NuGet.config Directory.Build.props ./
COPY src/ConfigurationService.Domain/ConfigurationService.Domain.csproj src/ConfigurationService.Domain/
COPY src/ConfigurationService.Persistence.PostgreSql/ConfigurationService.Persistence.PostgreSql.csproj src/ConfigurationService.Persistence.PostgreSql/
COPY src/ConfigurationService.Api/ConfigurationService.Api.csproj src/ConfigurationService.Api/
RUN dotnet restore src/ConfigurationService.Api/ConfigurationService.Api.csproj

COPY src/ src/
RUN dotnet publish src/ConfigurationService.Api/ConfigurationService.Api.csproj \
    -c Release --no-restore -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:446dbac5f41166b69462c29c109999b5bfc893993c4fe112cfe4a25e953272c5 AS final
WORKDIR /app
COPY --from=build /app/publish .

# Non-root: the base image ships a user "app" (UID 1654). Numeric USER lets Kubernetes verify runAsNonRoot.
USER 1654:1654
# HTTP_PORTS, not URLS (URLS would override it); deployments add the operations port: ASPNETCORE_HTTP_PORTS="8080;9090".
ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_EnableDiagnostics=0 \
    DOTNET_gcServer=0
EXPOSE 8080
# The same image runs the API (default) and jobs: `dotnet ConfigurationService.Api.dll --job retention`.
ENTRYPOINT ["dotnet", "ConfigurationService.Api.dll"]
