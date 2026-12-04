FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG MONGO_DRIVER_VERSION=3.1.0
ENV MongoDbVersion=$MONGO_DRIVER_VERSION
WORKDIR /source
COPY nuget.config Directory.Build.props LegacyMongoProxy.slnx ./
COPY src/LegacyMongoProxy.Core/LegacyMongoProxy.Core.csproj src/LegacyMongoProxy.Core/
COPY src/LegacyMongoProxy/LegacyMongoProxy.csproj src/LegacyMongoProxy/
COPY test/LegacyMongoProxy.Tests/LegacyMongoProxy.Tests.csproj test/LegacyMongoProxy.Tests/
RUN dotnet restore LegacyMongoProxy.slnx
COPY src/ src/
COPY test/ test/
RUN dotnet publish src/LegacyMongoProxy/LegacyMongoProxy.csproj --no-restore -c Release -o /app

FROM build AS tests
RUN dotnet build test/LegacyMongoProxy.Tests/LegacyMongoProxy.Tests.csproj --no-restore
ENTRYPOINT ["dotnet", "test", "test/LegacyMongoProxy.Tests/LegacyMongoProxy.Tests.csproj", "--no-build", "--logger", "console;verbosity=normal"]

FROM build AS smoke-build
COPY tools/ContainerSmoke/ tools/ContainerSmoke/
RUN dotnet publish tools/ContainerSmoke/ContainerSmoke.csproj -c Release -o /smoke

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS smoke
WORKDIR /smoke
COPY --from=smoke-build /smoke .
USER $APP_UID
ENTRYPOINT ["dotnet", "ContainerSmoke.dll"]

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app .
USER $APP_UID
ENV Proxy__ListenAddress=0.0.0.0
EXPOSE 27017
ENTRYPOINT ["dotnet", "LegacyMongoProxy.dll"]
