# Spec game-analytics G1: the Analytics service image. Build context is the repo root:
#   docker build -f infra/analytics/Dockerfile -t rpg-analytics .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props Rpg.slnx ./
COPY src/Rpg.Contracts/Rpg.Contracts.csproj src/Rpg.Contracts/
COPY src/Rpg.Verification/Rpg.Verification.csproj src/Rpg.Verification/
COPY src/Rpg.Hosting/Rpg.Hosting.csproj src/Rpg.Hosting/
COPY src/Rpg.Analytics/Rpg.Analytics.csproj src/Rpg.Analytics/
RUN dotnet restore src/Rpg.Analytics/Rpg.Analytics.csproj
COPY src/Rpg.Contracts src/Rpg.Contracts
COPY src/Rpg.Verification src/Rpg.Verification
COPY src/Rpg.Hosting src/Rpg.Hosting
COPY src/Rpg.Analytics src/Rpg.Analytics
RUN dotnet publish src/Rpg.Analytics/Rpg.Analytics.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
RUN apt-get update && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/*
COPY --from=build /app /app
WORKDIR /app
EXPOSE 5200
ENTRYPOINT ["dotnet", "Rpg.Analytics.dll"]
