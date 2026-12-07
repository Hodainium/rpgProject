# Spec economy-split E1: the Economy service image. Build context is the repo root:
#   docker build -f infra/economy/Dockerfile -t rpg-economy .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props Rpg.slnx ./
COPY src/Rpg.Contracts/Rpg.Contracts.csproj src/Rpg.Contracts/
COPY src/Rpg.Hosting/Rpg.Hosting.csproj src/Rpg.Hosting/
COPY src/Rpg.Verification/Rpg.Verification.csproj src/Rpg.Verification/
COPY src/Rpg.Economy/Rpg.Economy.csproj src/Rpg.Economy/
COPY src/Rpg.EconomyApi/Rpg.EconomyApi.csproj src/Rpg.EconomyApi/
RUN dotnet restore src/Rpg.EconomyApi/Rpg.EconomyApi.csproj
COPY src/Rpg.Contracts src/Rpg.Contracts
COPY src/Rpg.Hosting src/Rpg.Hosting
COPY src/Rpg.Verification src/Rpg.Verification
COPY src/Rpg.Economy src/Rpg.Economy
COPY src/Rpg.EconomyApi src/Rpg.EconomyApi
RUN dotnet publish src/Rpg.EconomyApi/Rpg.EconomyApi.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
RUN apt-get update && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/*
COPY --from=build /app /app
# The demo's card catalog, card economy and reward rules (read at startup by the seeders).
COPY infra/economy/card_catalog.json infra/economy/card_economy.json infra/economy/reward_rules.json /app/seed/
WORKDIR /app
EXPOSE 5400
ENTRYPOINT ["dotnet", "Rpg.EconomyApi.dll"]
