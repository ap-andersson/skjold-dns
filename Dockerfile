# syntax=docker/dockerfile:1

# --- Web UI ---
FROM node:22-alpine AS web
WORKDIR /web
COPY web/package.json web/package-lock.json ./
RUN npm ci
COPY web/ ./
RUN npm run build

# --- Server ---
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props ./
COPY src/Skjold.Dns/Skjold.Dns.csproj src/Skjold.Dns/
COPY src/Skjold.Server/Skjold.Server.csproj src/Skjold.Server/
RUN dotnet restore src/Skjold.Server/Skjold.Server.csproj
COPY src/ src/
RUN dotnet publish src/Skjold.Server -c Release -o /app --no-restore -p:UseAppHost=false
COPY --from=web /web/dist /app/wwwroot
# The runtime image has no shell, so prepare the data directory here.
RUN mkdir -p /data

# --- Runtime: small, no shell, runs as non-root user "app" (uid 1654) ---
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled
WORKDIR /app
COPY --from=build /app ./
COPY --from=build --chown=1654:1654 /data /data
ENV Skjold__DataDir=/data \
    ASPNETCORE_HTTP_PORTS=8080
VOLUME /data
EXPOSE 53/udp 53/tcp 8080/tcp
ENTRYPOINT ["dotnet", "Skjold.Server.dll"]
