# Build:  docker build --build-arg GIT_COMMIT=$(git rev-parse HEAD) -t voicereset .
# Run:    see docs/SETUP.md

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/VoiceReset.Api/VoiceReset.Api.csproj src/VoiceReset.Api/
RUN dotnet restore src/VoiceReset.Api/VoiceReset.Api.csproj
COPY src/ src/
RUN dotnet publish src/VoiceReset.Api/VoiceReset.Api.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
ARG GIT_COMMIT=unknown
ENV GIT_COMMIT=$GIT_COMMIT \
    ASPNETCORE_HTTP_PORTS=8080 \
    Store__Path=/data/voicereset.db
WORKDIR /app
COPY --from=build /app .
# The session store. Mount a volume here so sessions survive the container being replaced.
RUN mkdir /data && chown $APP_UID /data
VOLUME /data
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "VoiceReset.Api.dll"]
