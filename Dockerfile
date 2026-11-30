# Stage 1: Build and publish using the .NET 10 SDK
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY global.json chat.csproj ./
RUN dotnet restore chat.csproj

COPY . ./
RUN dotnet publish chat.csproj -c Release -o /app/publish --no-restore

# Stage 2: Minimal .NET 10 ASP.NET Core runtime image (for built-in Kestrel WebSocket frontend)
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

# Create persistent database directory owned by the built-in non-root user
RUN mkdir -p /data && chown ${APP_UID}:${APP_UID} /data

COPY --from=build --chown=${APP_UID}:${APP_UID} /app/publish ./

ENV CHAT_PORT=9000
ENV CHAT_SSH_PORT=2222
ENV CHAT_IRC_PORT=6667
ENV CHAT_IRC_TLS_PORT=6697
ENV CHAT_WEB_PORT=8080
ENV CHAT_DB_PATH=/data/chat.db
ENV CHAT_SSH_IDLE_TIMEOUT=1800

EXPOSE 9000 2222 6667 6697 8080
VOLUME ["/data"]

USER ${APP_UID}

ENTRYPOINT ["dotnet", "chat.dll"]
