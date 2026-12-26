FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
# Switch back to root temporarily to install ping
USER root

# Install ping (from iputils-ping), and the library Npgsql looks for at every start.
# Without it the connection works too, but the log shows an error.
RUN apt-get update && apt-get install -y iputils-ping libgssapi-krb5-2 && rm -rf /var/lib/apt/lists/*

RUN mkdir -p /home/app/.aspnet/DataProtection-Keys \
    && chown -R $APP_UID /home/app/.aspnet
    
# Switch back to app user
USER $APP_UID
WORKDIR /app
EXPOSE 8080
EXPOSE 8081

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
COPY ["Directory.Build.props", "./"]
COPY ["Api/Api.csproj", "Api/"]
COPY ["application/Hannibal/Hannibal.csproj", "application/Hannibal/"]
COPY ["Tools/Tools.csproj", "Tools/"]
COPY ["external/OAuth2/OAuth2/OAuth2.csproj", "external/OAuth2/OAuth2/"]
COPY Api/ Api/
COPY application/ application/
COPY Tools/ Tools/
COPY external/OAuth2/ external/OAuth2/

RUN dotnet restore "Api/Api.csproj"
RUN find /src -ls
WORKDIR "/src/Api"
RUN dotnet build "./Api.csproj" -c $BUILD_CONFIGURATION -o /app/build

FROM build AS publish-api
ARG BUILD_CONFIGURATION=Release
RUN dotnet publish "./Api.csproj" -c $BUILD_CONFIGURATION -o /app/publish/api /p:UseAppHost=false

FROM base AS final-api
WORKDIR /app
COPY --from=publish-api /app/publish/api .
ENTRYPOINT ["dotnet", "Api.dll"]
