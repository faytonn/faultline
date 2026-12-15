FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props ./
COPY src/Faultline.Sandbox/Faultline.Sandbox.csproj src/Faultline.Sandbox/
RUN dotnet restore src/Faultline.Sandbox/Faultline.Sandbox.csproj
COPY src/Faultline.Sandbox/ src/Faultline.Sandbox/
RUN dotnet publish src/Faultline.Sandbox/Faultline.Sandbox.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Faultline.Sandbox.dll"]
