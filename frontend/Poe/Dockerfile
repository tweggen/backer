FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
USER $APP_UID
WORKDIR /app
EXPOSE 8080
EXPOSE 8081

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
COPY ["Directory.Build.props", "./"]
COPY ["frontend/Poe/Poe.csproj", "frontend/Poe/"]
COPY ["application/Hannibal/Hannibal.csproj", "application/Hannibal/"]
COPY ["Tools/Tools.csproj", "Tools/"]
COPY ["external/OAuth2/OAuth2/OAuth2.csproj", "external/OAuth2/OAuth2/"]
COPY frontend/ frontend/
COPY application/ application/
COPY Tools/ Tools/
COPY external/OAuth2 external/OAuth2

RUN dotnet restore "frontend/Poe/Poe.csproj"
WORKDIR "/src/frontend/Poe"
RUN dotnet build "./Poe.csproj" -c $BUILD_CONFIGURATION -o /app/build

FROM build AS publish-poe
ARG BUILD_CONFIGURATION=Release
RUN dotnet publish "./Poe.csproj" -c $BUILD_CONFIGURATION -o /app/publish/poe /p:UseAppHost=false

FROM base AS final-poe
WORKDIR /app
COPY --from=publish-poe /app/publish/poe .
ENTRYPOINT ["dotnet", "Poe.dll"]
