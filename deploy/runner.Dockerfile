FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props ./
COPY src/Faultline.World/Faultline.World.csproj src/Faultline.World/
COPY src/Faultline.Runner/Faultline.Runner.csproj src/Faultline.Runner/
RUN dotnet restore src/Faultline.Runner/Faultline.Runner.csproj
COPY src/Faultline.World/ src/Faultline.World/
COPY src/Faultline.Runner/ src/Faultline.Runner/
RUN dotnet publish src/Faultline.Runner/Faultline.Runner.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
USER $APP_UID
ENTRYPOINT ["dotnet", "faultline.dll"]
