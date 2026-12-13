# syntax=docker/dockerfile:1

FROM --platform=$BUILDPLATFORM node:26-alpine@sha256:86e5f875d14818ce8131f24a3e8936c20694140045b8f03b645e60534852424e AS ui

WORKDIR /web

COPY web/package*.json ./

RUN --mount=type=cache,id=npm,target=/root/.npm \
    npm ci --no-audit --no-fund

COPY web/ ./

RUN npm run build

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0-alpine@sha256:044eb0d119adb0b9f8a2a9ad039742d61aa70ff17a8e9d67648464250da0193e AS build
SHELL ["/bin/sh", "-c"]
ARG TARGETARCH
ARG APP_VERSION=""

ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1

WORKDIR /src

COPY MobyGuard/*.csproj ./MobyGuard/

RUN dotnet restore ./MobyGuard/MobyGuard.csproj -a "${TARGETARCH/amd64/x64}" --use-current-runtime

COPY MobyGuard/ ./MobyGuard/

RUN dotnet publish ./MobyGuard/MobyGuard.csproj \
      -c Release \
      -a "${TARGETARCH/amd64/x64}" \
      --use-current-runtime \
      --self-contained false \
      --no-restore \
      ${APP_VERSION:+-p:Version=${APP_VERSION#v}} \
      -o /app/out \
    && cp ./MobyGuard/appsettings.example.json /app/out/appsettings.json

FROM mcr.microsoft.com/dotnet/aspnet:10.0-alpine@sha256:9dd98219c969bce690111b002347724bbcb903c4604ec3bd09b452ed640b816a AS final

WORKDIR /app

ARG UID=10001
RUN adduser \
    --disabled-password \
    --gecos "" \
    --home "/nonexistent" \
    --shell "/sbin/nologin" \
    --no-create-home \
    --uid "${UID}" \
    appuser \
    && apk add --no-cache curl \
    && mkdir -p /app/certs /app/data \
    && chown -R appuser:appuser /app

COPY --from=build --chown=appuser:appuser /app/out .
COPY --from=ui --chown=appuser:appuser /MobyGuard/wwwroot ./wwwroot

USER appuser

EXPOSE 8080

ARG APP_VERSION="0.0.0-dev"
ARG REVISION=""
LABEL org.opencontainers.image.title="MobyGuard" \
      org.opencontainers.image.description="Self-hosted control plane for Docker Distribution and OCI registries with fine-grained RBAC, ECDSA token authentication and a web dashboard." \
      org.opencontainers.image.url="https://github.com/sbairamis/MobyGuard" \
      org.opencontainers.image.source="https://github.com/sbairamis/MobyGuard" \
      org.opencontainers.image.documentation="https://github.com/sbairamis/MobyGuard#readme" \
      org.opencontainers.image.licenses="MIT" \
      org.opencontainers.image.version="${APP_VERSION#v}" \
      org.opencontainers.image.revision="${REVISION}"

ENTRYPOINT ["dotnet", "MobyGuard.dll"]
