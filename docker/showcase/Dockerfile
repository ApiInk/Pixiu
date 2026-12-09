# Pixiu — 30-Second Real-Time Visual Arena Showcase (Gateway + Battle + embedded /demo)
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src

COPY Directory.Build.props Directory.Build.targets Directory.Packages.props README.md LICENSE NOTICE Pixiu.slnx ./
COPY src/ src/
COPY samples/Pixiu.Showcase.Arena/ samples/Pixiu.Showcase.Arena/

RUN dotnet publish samples/Pixiu.Showcase.Arena/Pixiu.Showcase.Arena.csproj \
    -c Release -o /app/publish

FROM mcr.microsoft.com/dotnet/runtime:11.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish ./

ENV PIXIU_BIND_IP=0.0.0.0 \
    PIXIU_HTTP_PORT=15000 \
    PIXIU_WS_PORT=20884 \
    PIXIU_RPC_PORT=20990 \
    PIXIU_INITIAL_BOTS=150

EXPOSE 15000 20884
ENTRYPOINT ["dotnet", "Pixiu.Showcase.Arena.dll"]
