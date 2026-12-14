# Spec game-analytics G1: the Analytics service image. Build context is the repo root:
#   docker build -f infra/analytics/Dockerfile -t rpg-analytics .
# Spec live-dashboard L18: the web dashboard is built here too and baked in, so one image is one release of site and API (what was
# tested is what runs, every replica serves the same files, rollback is the previous tag). Nothing environment-specific is
# compiled into the site: it reads dashboard-config from this service at start.

# The site (web-dashboard/.nvmrc: Node 22). npm ci installs exactly package-lock.json; only dist reaches the runtime stage.
FROM node:22-bookworm-slim AS web
WORKDIR /web
COPY web-dashboard/package.json web-dashboard/package-lock.json ./
RUN npm ci --no-fund --no-audit
COPY web-dashboard/ ./
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props Rpg.slnx ./
COPY src/Rpg.Contracts/Rpg.Contracts.csproj src/Rpg.Contracts/
COPY src/Rpg.Hosting/Rpg.Hosting.csproj src/Rpg.Hosting/
COPY src/Rpg.Analytics/Rpg.Analytics.csproj src/Rpg.Analytics/
RUN dotnet restore src/Rpg.Analytics/Rpg.Analytics.csproj
COPY src/Rpg.Contracts src/Rpg.Contracts
COPY src/Rpg.Hosting src/Rpg.Hosting
COPY src/Rpg.Analytics src/Rpg.Analytics
RUN dotnet publish src/Rpg.Analytics/Rpg.Analytics.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
RUN apt-get update && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/*
COPY --from=build /app /app
COPY --from=web /web/dist /app/dashboard
ENV Analytics__DashboardPath=/app/dashboard
WORKDIR /app
EXPOSE 5200
ENTRYPOINT ["dotnet", "Rpg.Analytics.dll"]
