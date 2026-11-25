FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source
COPY global.json ./
COPY src/Warehouse.Web/Warehouse.Web.csproj src/Warehouse.Web/
RUN dotnet restore src/Warehouse.Web/Warehouse.Web.csproj
COPY src/Warehouse.Web/ src/Warehouse.Web/
RUN dotnet publish src/Warehouse.Web/Warehouse.Web.csproj -c Release -o /out --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out ./
USER app
EXPOSE 8080
ENTRYPOINT ["dotnet", "Warehouse.Web.dll"]
