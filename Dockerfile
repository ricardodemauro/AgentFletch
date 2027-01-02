FROM node:24.22.3-bookworm-slim@sha256:873f586f3794f52281bd039bf02c048a0be08fde619338f9941bad1eb6b34530 AS client
WORKDIR /client
ENV NG_CLI_ANALYTICS=false npm_config_update_notifier=false
COPY web/Client/package*.json ./
RUN npm ci --ignore-scripts --no-audit --no-fund
COPY web/Client/ ./
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0.405-noble@sha256:20ea3ff66cb468380b277c332b64cf816a385e44179a11f43fbd9385de4b0f60 AS build
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE=true
WORKDIR /src
COPY . .
RUN dotnet restore web/Host --locked-mode -warnaserror
COPY --from=client /client/dist/client/ web/Client/dist/client/
RUN dotnet publish web/Host -c Release --no-restore --self-contained false -warnaserror \
    -p:LocalContainer=true -p:PathMap=/src=/_/ -o /publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0.16-noble@sha256:482bca7e7729e4a3231f67968b91a9ae167943e8d9f1c9b3e8f4ec0216c3afeb
WORKDIR /app
COPY --from=build /publish/ ./
RUN install -d -m 0700 -o app -g app /state /identity
USER app
ENV DOTNET_EnableDiagnostics=0 DOTNET_CLI_TELEMETRY_OPTOUT=1
HEALTHCHECK --interval=30s --timeout=8s --start-period=15s --retries=3 \
  CMD ["dotnet","AgentFletch.Web.dll","--health"]
ENTRYPOINT ["dotnet","AgentFletch.Web.dll"]
