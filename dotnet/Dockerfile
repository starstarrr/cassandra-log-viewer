# Images for the C# shipping path. Build from the repository root:
#
#   docker build -f dotnet/Dockerfile --target ingest -t logship-ingest:dev .
#   docker build -f dotnet/Dockerfile --target agent  -t logship-agent:dev .

FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
# Restore first so the package layer is cached until a project file changes.
COPY dotnet/global.json dotnet/Directory.Build.props dotnet/LogShip.sln ./
COPY dotnet/protos/ protos/
COPY dotnet/src/LogShip.Contracts/LogShip.Contracts.csproj src/LogShip.Contracts/
COPY dotnet/src/LogShip.Agent/LogShip.Agent.csproj src/LogShip.Agent/
COPY dotnet/src/LogShip.Ingest/LogShip.Ingest.csproj src/LogShip.Ingest/
RUN dotnet restore src/LogShip.Agent/LogShip.Agent.csproj \
 && dotnet restore src/LogShip.Ingest/LogShip.Ingest.csproj
COPY dotnet/src/ src/
RUN dotnet publish src/LogShip.Agent/LogShip.Agent.csproj -c Release --no-restore -o /out/agent \
 && dotnet publish src/LogShip.Ingest/LogShip.Ingest.csproj -c Release --no-restore -o /out/ingest

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS ingest
WORKDIR /app
COPY --from=build /out/ingest ./
COPY opensearch/index-template.json /app/opensearch/index-template.json
ENV Kestrel__Endpoints__Grpc__Url=http://0.0.0.0:5100 \
    Kestrel__Endpoints__Grpc__Protocols=Http2 \
    Ingest__IndexTemplatePath=/app/opensearch/index-template.json
EXPOSE 5100
USER $APP_UID
ENTRYPOINT ["dotnet", "LogShip.Ingest.dll"]

FROM mcr.microsoft.com/dotnet/runtime:8.0 AS agent
WORKDIR /app
COPY --from=build /out/agent ./
USER $APP_UID
ENTRYPOINT ["dotnet", "logship-agent.dll"]
