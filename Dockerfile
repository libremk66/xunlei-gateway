# syntax=docker/dockerfile:1

FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

COPY src/XunLei.Gateway/XunLei.Gateway.csproj src/XunLei.Gateway/
RUN dotnet restore src/XunLei.Gateway/XunLei.Gateway.csproj

COPY src/ src/
RUN dotnet publish src/XunLei.Gateway/XunLei.Gateway.csproj \
    -c Release \
    -o /app/publish \
    /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime

# curl only for the container healthcheck
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/*

WORKDIR /app
COPY --from=build /app/publish .

ENV ASPNETCORE_URLS=http://+:8080 \
    DOTNET_EnableDiagnostics=0 \
    HOME=/tmp

USER $APP_UID
EXPOSE 8080

ENTRYPOINT ["dotnet", "XunLei.Gateway.dll"]
