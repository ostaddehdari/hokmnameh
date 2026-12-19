# Build context MUST be the repository root so .NET links the shared Unity rules source.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet restore backend/src/Hokmnameh.Api/Hokmnameh.Api.csproj
RUN dotnet publish backend/src/Hokmnameh.Api/Hokmnameh.Api.csproj -c Release -o /out --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
ARG HOKM_SOURCE_SHA=unknown
ARG HOKM_RELEASE_VERSION=dev
LABEL org.opencontainers.image.title="Hokmnameh API" \
      org.opencontainers.image.revision="${HOKM_SOURCE_SHA}" \
      org.opencontainers.image.version="${HOKM_RELEASE_VERSION}" \
      org.opencontainers.image.source="https://github.com/ostaddehdari/hokmnameh"
# Npgsql's GSSAPI probe needs the native Kerberos library even when password auth is used.
# curl is used only by the local, credential-free readiness probe.
RUN apt-get update \
    && apt-get install -y --no-install-recommends libgssapi-krb5-2 curl \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /out .
# Published content can preserve restrictive modes from a server checkout (umask 077).
# Make the immutable application tree readable/traversable by UID 10001 without granting write access.
RUN chmod -R a+rX /app
# Keep the runtime identity deterministic and non-root across image revisions.
# The application has no writable application directory; Compose provides only /tmp.
USER 10001:10001
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
HEALTHCHECK --interval=15s --timeout=5s --start-period=30s --retries=5 CMD curl -fsS --max-time 4 http://127.0.0.1:8080/hokmnameh/health/ready >/dev/null || exit 1
ENTRYPOINT ["dotnet", "Hokmnameh.Api.dll"]
