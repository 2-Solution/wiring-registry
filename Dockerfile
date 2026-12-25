# Wiring Registry — .NET 10 (LTS) API. Build context = repository root.
# Multi-arch: build with `docker buildx build --platform linux/amd64,linux/arm64`.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Restore separately for better layer caching.
COPY Directory.Build.props ./
COPY src/Wiring.Registry/Wiring.Registry.csproj src/Wiring.Registry/
RUN dotnet restore src/Wiring.Registry/Wiring.Registry.csproj

COPY src/ src/
RUN dotnet publish src/Wiring.Registry/Wiring.Registry.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
ENV ASPNETCORE_URLS=http://+:8080 \
    DOTNET_EnableDiagnostics=0 \
    Wiring__Database="Data Source=/data/wiring-registry.db"
COPY --from=build /app/publish .

# SQLite store lives in /data — mount a volume there.
RUN mkdir -p /data && chown $APP_UID /data
VOLUME /data

# Run as the non-root user shipped with the aspnet images.
USER $APP_UID
EXPOSE 8080

ENTRYPOINT ["dotnet", "Wiring.Registry.dll"]
