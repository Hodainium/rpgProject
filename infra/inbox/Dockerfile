# Spec player-inbox I1 (slice 4e): the Inbox service image. Build context is the repo root:
#   docker build -f infra/inbox/Dockerfile -t rpg-inbox .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props Rpg.slnx ./
COPY src/Rpg.Contracts/Rpg.Contracts.csproj src/Rpg.Contracts/
COPY src/Rpg.Hosting/Rpg.Hosting.csproj src/Rpg.Hosting/
COPY src/Rpg.Inbox/Rpg.Inbox.csproj src/Rpg.Inbox/
RUN dotnet restore src/Rpg.Inbox/Rpg.Inbox.csproj
COPY src/Rpg.Contracts src/Rpg.Contracts
COPY src/Rpg.Hosting src/Rpg.Hosting
COPY src/Rpg.Inbox src/Rpg.Inbox
RUN dotnet publish src/Rpg.Inbox/Rpg.Inbox.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
RUN apt-get update && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/*
COPY --from=build /app /app
WORKDIR /app
EXPOSE 5500
ENTRYPOINT ["dotnet", "Rpg.Inbox.dll"]
