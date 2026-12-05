# syntax=docker/dockerfile:1

# Build argument for custom CA certificates directory (relative to build context)
ARG CUSTOM_CERT_DIR="certs"

FROM golang:1.24 AS d2-build
RUN go install oss.terrastruct.com/d2@v0.7.0

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
COPY --from=d2-build /go/bin/d2 /usr/local/bin/d2
# Install curl for Docker health checks, ca-certificates for custom CA support, and git for partial clones / ls-files
RUN apt-get update && apt-get install -y --no-install-recommends curl ca-certificates git && rm -rf /var/lib/apt/lists/*

# Install custom CA certificates (.crt or .pem) from CUSTOM_CERT_DIR in the build context, if present
ARG CUSTOM_CERT_DIR
RUN --mount=type=bind,target=/tmp/build-context \
    CERT_SRC="/tmp/build-context/${CUSTOM_CERT_DIR}"; \
    if [ -n "${CUSTOM_CERT_DIR}" ] && [ -d "${CERT_SRC}" ]; then \
        mkdir -p /usr/local/share/ca-certificates/custom && \
        find "${CERT_SRC}" -type f \( -name '*.crt' -o -name '*.pem' \) | while IFS= read -r cert; do \
            name=$(basename "${cert}"); \
            cp "${cert}" "/usr/local/share/ca-certificates/custom/${name%.*}.crt"; \
        done && \
        update-ca-certificates; \
    else \
        echo "No custom certificates found in '${CUSTOM_CERT_DIR}', skipping."; \
    fi

# Pre-create the data directory owned by the app user so a fresh named volume mounted at /data is writable (SQLite needs to create journal files there).
RUN mkdir -p /data && chown $APP_UID:$APP_UID /data
USER $APP_UID
WORKDIR /app
EXPOSE 8080
EXPOSE 8081

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
# Copy Central Package Management files first
COPY ["Directory.Packages.props", "./"]
COPY ["Directory.Build.props", "./"]
COPY ["src/OpenDeepWiki/OpenDeepWiki.csproj", "src/OpenDeepWiki/"]
COPY ["src/OpenDeepWiki.EFCore/OpenDeepWiki.EFCore.csproj", "src/OpenDeepWiki.EFCore/"]
COPY ["src/OpenDeepWiki.Entities/OpenDeepWiki.Entities.csproj", "src/OpenDeepWiki.Entities/"]
COPY ["src/EFCore/OpenDeepWiki.Sqlite/OpenDeepWiki.Sqlite.csproj", "src/EFCore/OpenDeepWiki.Sqlite/"]
COPY ["src/EFCore/OpenDeepWiki.Postgresql/OpenDeepWiki.Postgresql.csproj", "src/EFCore/OpenDeepWiki.Postgresql/"]
COPY ["framework/OpenDeepWiki.Cache.Abstractions/OpenDeepWiki.Cache.Abstractions.csproj", "framework/OpenDeepWiki.Cache.Abstractions/"]
COPY ["framework/OpenDeepWiki.Cache.DependencyInjection/OpenDeepWiki.Cache.DependencyInjection.csproj", "framework/OpenDeepWiki.Cache.DependencyInjection/"]
COPY ["framework/OpenDeepWiki.Cache.Memory/OpenDeepWiki.Cache.Memory.csproj", "framework/OpenDeepWiki.Cache.Memory/"]
RUN dotnet restore "src/OpenDeepWiki/OpenDeepWiki.csproj"
COPY . .
WORKDIR "/src/src/OpenDeepWiki"
RUN dotnet build "./OpenDeepWiki.csproj" -c $BUILD_CONFIGURATION -o /app/build

FROM build AS publish
ARG BUILD_CONFIGURATION=Release
RUN dotnet publish "./OpenDeepWiki.csproj" -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false

FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .
ENTRYPOINT ["dotnet", "OpenDeepWiki.dll"]
