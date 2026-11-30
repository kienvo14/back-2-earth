# Back2Earth load balancer. Build context: dotnet/  (see compose.yaml at the repo root)
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props ./
COPY src/Back2Earth.LoadBalancer/Back2Earth.LoadBalancer.csproj src/Back2Earth.LoadBalancer/
RUN dotnet restore src/Back2Earth.LoadBalancer/Back2Earth.LoadBalancer.csproj
COPY src/Back2Earth.LoadBalancer/ src/Back2Earth.LoadBalancer/
RUN dotnet publish src/Back2Earth.LoadBalancer/Back2Earth.LoadBalancer.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
ENV LoadBalancer__ListenUrl=http://0.0.0.0:8787 \
    LoadBalancer__AdminListenAddress=0.0.0.0
EXPOSE 8787 8790
USER $APP_UID
ENTRYPOINT ["dotnet", "Back2Earth.LoadBalancer.dll"]
