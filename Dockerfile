# Build context is the repo root:  docker build -t idemcommerce-api .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props ./
COPY src/IdemCommerce.Api/IdemCommerce.Api.csproj src/IdemCommerce.Api/
# IdemPipeline 0.1.0 is restored from nuget.org.
RUN dotnet restore src/IdemCommerce.Api/IdemCommerce.Api.csproj
COPY src/ src/
RUN dotnet publish src/IdemCommerce.Api/IdemCommerce.Api.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "IdemCommerce.Api.dll"]
