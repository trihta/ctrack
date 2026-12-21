# One Dockerfile for every service: docker build --build-arg PROJECT=Ctrack.Api .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG PROJECT
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY src/ src/
COPY db/ db/
RUN dotnet publish "src/${PROJECT}/${PROJECT}.csproj" -c Release -o /out /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0
ARG PROJECT
ENV CTRACK_ENTRY="${PROJECT}.dll" \
    ASPNETCORE_URLS=http://+:8080 \
    DOTNET_gcServer=0
WORKDIR /app
COPY --from=build /out .
# Writable folder for persisted keys (a Docker volume is mounted here).
RUN mkdir -p /data/keys && chown "$APP_UID" /data/keys
USER $APP_UID
ENTRYPOINT ["sh", "-c", "exec dotnet \"$CTRACK_ENTRY\" \"$@\"", "--"]
