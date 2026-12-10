# Spec challenges J2 (slice 4j): the Challenges service image. Build context is the repo root:
#   docker build -f infra/challenges/Dockerfile -t rpg-challenges .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props Rpg.slnx ./
COPY src/Rpg.Contracts/Rpg.Contracts.csproj src/Rpg.Contracts/
COPY src/Rpg.Hosting/Rpg.Hosting.csproj src/Rpg.Hosting/
COPY src/Rpg.Verification/Rpg.Verification.csproj src/Rpg.Verification/
COPY src/Rpg.Challenges/Rpg.Challenges.csproj src/Rpg.Challenges/
RUN dotnet restore src/Rpg.Challenges/Rpg.Challenges.csproj
COPY src/Rpg.Contracts src/Rpg.Contracts
COPY src/Rpg.Hosting src/Rpg.Hosting
COPY src/Rpg.Verification src/Rpg.Verification
COPY src/Rpg.Challenges src/Rpg.Challenges
RUN dotnet publish src/Rpg.Challenges/Rpg.Challenges.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
RUN apt-get update && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/*
COPY --from=build /app /app
# The seeds (read at startup, only into empty tables): reward_rules.json, and challenge_catalog.json once the Godot export wrote it.
COPY infra/challenges/*.json /app/seed/
WORKDIR /app
EXPOSE 5300
ENTRYPOINT ["dotnet", "Rpg.Challenges.dll"]
