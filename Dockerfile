# syntax=docker/dockerfile:1
# Project Monitor — one image for the app container. .NET 10 (LTS) on Ubuntu 24.04 ("noble").

FROM mcr.microsoft.com/dotnet/sdk:10.0-noble AS build
WORKDIR /src
COPY ProjectMonitor.sln dotnet-tools.json ./
COPY src/ProjectMonitor/ProjectMonitor.csproj src/ProjectMonitor/
RUN dotnet restore src/ProjectMonitor/ProjectMonitor.csproj
COPY src/ src/
RUN dotnet publish src/ProjectMonitor/ProjectMonitor.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble AS runtime
# pg_dump for pre-migration backups. Ubuntu 24.04 ships PostgreSQL 16 client tools, matching the postgres:16 image.
RUN apt-get update \
 && apt-get install -y --no-install-recommends postgresql-client-16 curl \
 && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app ./
RUN mkdir -p /data/keys /data/backups && chown -R app:app /data
USER app
ENV ASPNETCORE_URLS=http://+:8080 \
    ASPNETCORE_ENVIRONMENT=Production \
    DataProtection__KeysPath=/data/keys \
    Backup__Directory=/data/backups \
    Backup__PgDumpPath=/usr/bin/pg_dump \
    Backup__RequirePreMigrationBackup=true
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=5s --start-period=60s CMD curl -fsS http://localhost:8080/healthz || exit 1
ENTRYPOINT ["./ProjectMonitor"]
