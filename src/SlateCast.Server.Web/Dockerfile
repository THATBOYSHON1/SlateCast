# Multi-stage Linux container for SlateCast.Server.Web (Azure Container Apps Consumption)
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY ["src/SlateCast.Shared/SlateCast.Shared.csproj", "src/SlateCast.Shared/"]
COPY ["src/SlateCast.Server.Web/SlateCast.Server.Web.csproj", "src/SlateCast.Server.Web/"]
RUN dotnet restore "src/SlateCast.Server.Web/SlateCast.Server.Web.csproj"

COPY ["src/SlateCast.Shared/", "src/SlateCast.Shared/"]
COPY ["src/SlateCast.Server.Web/", "src/SlateCast.Server.Web/"]
RUN dotnet publish "src/SlateCast.Server.Web/SlateCast.Server.Web.csproj" -c Release -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
ENV ASPNETCORE_URLS=http://+:8080
ENV ASPNETCORE_ENVIRONMENT=Production
EXPOSE 8080

USER $APP_UID
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "SlateCast.Server.Web.dll"]
