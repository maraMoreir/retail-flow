# syntax=docker/dockerfile:1.7-labs
#
# One Dockerfile for every cloud host. The host is chosen at build time:
#
#   docker build -f docker/hosts/Dockerfile \
#     --build-arg PROJECT=src/Hosts/RetailFlow.Api/RetailFlow.Api.csproj \
#     --build-arg ASSEMBLY=RetailFlow.Api -t retailflow-api .
#
# Build from the repository root. deploy/build-images.sh builds all of them with the
# right arguments; the CD workflow does the same and pushes to the registry.

ARG DOTNET_VERSION=10.0

FROM mcr.microsoft.com/dotnet/sdk:${DOTNET_VERSION} AS build
ARG PROJECT
WORKDIR /src

# Restore first, from the project files only, so a code change does not re-download packages.
COPY .editorconfig Directory.Build.props Directory.Packages.props global.json ./
COPY --parents src/**/*.csproj ./
RUN dotnet restore "${PROJECT}"

COPY src/ src/
ARG VERSION=0.0.0
RUN dotnet publish "${PROJECT}" -c Release -o /app --no-restore \
      /p:UseAppHost=false /p:Version=${VERSION}

# Ubuntu-based ASP.NET runtime: ICU and tzdata included (pt-BR formatting, store time
# zones), bash for the health check, and a non-root user (APP_UID) built in.
FROM mcr.microsoft.com/dotnet/aspnet:${DOTNET_VERSION} AS runtime
ARG ASSEMBLY
ARG VERSION=0.0.0
WORKDIR /app
COPY --from=build /app .
# A fixed name for the entry point, so ENTRYPOINT can call dotnet without a shell: sh would
# drop environment variables whose names are not shell identifiers, like the Gateway's
# ReverseProxy__Clusters__api__Destinations__api-1__Address.
RUN ln -s "${ASSEMBLY}.dll" entry.dll \
 && ln -s "${ASSEMBLY}.runtimeconfig.json" entry.runtimeconfig.json \
 && ln -s "${ASSEMBLY}.deps.json" entry.deps.json

ENV ASPNETCORE_URLS=http://+:8080 \
    ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_gcServer=1
LABEL org.opencontainers.image.source="https://github.com/maraMoreir/retail-flow" \
      org.opencontainers.image.version="${VERSION}" \
      org.opencontainers.image.title="${ASSEMBLY}"
EXPOSE 8080
# Where a host keeps state that must outlive the container - the Admin's cookie keys - on a
# volume; a new named volume takes this ownership, so the non-root user can write to it.
RUN mkdir -p /keys && chown "$APP_UID" /keys
USER $APP_UID

# No curl or wget in the runtime image: bash's /dev/tcp is enough to ask /health/live.
# Hosts without HTTP (Workers, OutboxRelay) get a process check in compose instead.
HEALTHCHECK --interval=15s --timeout=3s --start-period=30s --retries=3 \
    CMD ["bash", "-c", "exec 3<>/dev/tcp/127.0.0.1/8080 && printf 'GET /health/live HTTP/1.0\\r\\n\\r\\n' >&3 && head -1 <&3 | grep -q ' 200 '"]

ENTRYPOINT ["dotnet", "/app/entry.dll"]
