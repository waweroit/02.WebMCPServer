# syntax=docker/dockerfile:1
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0-noble AS build
ARG TARGETARCH
WORKDIR /src
COPY WebMCPSServer.csproj ./
RUN dotnet restore
COPY . ./

RUN case "$TARGETARCH" in amd64) playwright_rid=linux-x64 ;; arm64) playwright_rid=linux-arm64 ;; *) exit 1 ;; esac; \
    dotnet publish WebMCPSServer.csproj -c Release --no-restore -p:UseAppHost=false -p:PlaywrightPlatform="$playwright_rid" -o /publish \
    && mv /publish/.playwright /playwright

FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble
ARG TARGETARCH
WORKDIR /app
ENV ASPNETCORE_HTTP_PORTS=8080 \
    PLAYWRIGHT_BROWSERS_PATH=/ms-playwright \
    WebMcp__HttpUrl=http://0.0.0.0:8080 \
    WebMcp__DownloadDirectory=/data/downloads \
    WebMcp__BrowserEnabled=true
COPY --from=build /playwright ./.playwright
RUN set -eux; \
    case "$TARGETARCH" in amd64) playwright_arch=x64 ;; arm64) playwright_arch=arm64 ;; *) exit 1 ;; esac; \
    node=".playwright/node/linux-$playwright_arch/node"; \
    chmod a+rx "$node"; \
    "$node" .playwright/package/cli.js install --with-deps --only-shell chromium; \
    chmod -R a+rX "$PLAYWRIGHT_BROWSERS_PATH"; \
    apt-get update; \
    apt-get install -y --no-install-recommends curl; \
    rm -rf /var/lib/apt/lists/*; \
    install -d -o "$APP_UID" -g "$APP_UID" /data/downloads /data/google-ai-profile
COPY --from=build /publish ./
LABEL org.opencontainers.image.title="WebMCPSServer"
USER $APP_UID
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=3s --start-period=10s --retries=3 \
  CMD ["curl", "--fail", "--silent", "http://127.0.0.1:8080/health"]
ENTRYPOINT ["dotnet", "WebMCPSServer.dll"]
