# Back2Earth backend. Build context: dotnet/  (see compose.yaml at the repo root)
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props ./
COPY src/Back2Earth.Backend/Back2Earth.Backend.csproj src/Back2Earth.Backend/
RUN dotnet restore src/Back2Earth.Backend/Back2Earth.Backend.csproj
COPY src/Back2Earth.Backend/ src/Back2Earth.Backend/
RUN dotnet publish src/Back2Earth.Backend/Back2Earth.Backend.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
# Same settings as companion_server.py; keys come from the environment at run time, never the image.
ENV COMPANION_HOST=0.0.0.0 \
    COMPANION_PORT=8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "Back2Earth.Backend.dll"]
