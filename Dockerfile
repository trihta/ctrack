# One Dockerfile for every service: docker build --build-arg PROJECT=Ctrack.Api .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG PROJECT
WORKDIR /src
COPY global.json compatibility.json Directory.Build.props Directory.Packages.props ./
COPY src/ src/
COPY db/ db/
COPY plugins/ plugins/
# From release.yml: the number of this build, its day, and the newest agents there are (docs/versions.md).
ARG CTRACK_BUILD=dev
ARG CTRACK_BUILD_DATE=
ARG CTRACK_NEWEST_OCR_AGENT=
ARG CTRACK_NEWEST_BACKUP_AGENT=
ARG CTRACK_NEWEST_BANK_AGENT=
RUN dotnet publish "src/${PROJECT}/${PROJECT}.csproj" -c Release -o /out /p:UseAppHost=false "/p:CtrackBuild=${CTRACK_BUILD}" "/p:CtrackBuildDate=${CTRACK_BUILD_DATE}" \
      "/p:CtrackNewestOcrAgent=${CTRACK_NEWEST_OCR_AGENT}" "/p:CtrackNewestBackupAgent=${CTRACK_NEWEST_BACKUP_AGENT}" "/p:CtrackNewestBankAgent=${CTRACK_NEWEST_BANK_AGENT}"

FROM mcr.microsoft.com/dotnet/aspnet:11.0
ARG PROJECT
ENV CTRACK_ENTRY="${PROJECT}.dll" \
    ASPNETCORE_URLS=http://+:8080 \
    DOTNET_gcServer=0
WORKDIR /app
COPY --from=build /out .
# The migrator's image also runs the backup service: it needs PostgreSQL's own client in the server's version, and age.
RUN if [ "$PROJECT" = "Ctrack.Migrator" ]; then apt-get update && apt-get install -y --no-install-recommends ca-certificates postgresql-common age \
      && /usr/share/postgresql-common/pgdg/apt.postgresql.org.sh -y && apt-get install -y --no-install-recommends postgresql-client-17 \
      && rm -rf /var/lib/apt/lists/*; fi
# Writable folders (Docker volumes are mounted here): keys that protect cookies, encrypted backups, encrypted documents, what a plugin keeps itself.
RUN mkdir -p /data/keys /data/backups /data/files /data/plugin && chown "$APP_UID" /data/keys /data/backups /data/files /data/plugin && chmod 700 /data/plugin
USER $APP_UID
ENTRYPOINT ["sh", "-c", "exec dotnet \"$CTRACK_ENTRY\" \"$@\"", "--"]
