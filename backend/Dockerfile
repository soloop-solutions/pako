FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY backend/Pako.slnx .
COPY backend/Pako.Api/Pako.Api.csproj Pako.Api/
COPY backend/Pako.Domain/Pako.Domain.csproj Pako.Domain/
COPY backend/Pako.Infrastructure/Pako.Infrastructure.csproj Pako.Infrastructure/
COPY backend/Pako.Localization.Xk/Pako.Localization.Xk.csproj Pako.Localization.Xk/
COPY sef/src/Sef.Fiscal.Xk/Sef.Fiscal.Xk.csproj /sef/src/Sef.Fiscal.Xk/
COPY sef/src/Sef.Core/Sef.Core.csproj /sef/src/Sef.Core/
COPY sef/src/Sef.Contracts/Sef.Contracts.csproj /sef/src/Sef.Contracts/
COPY sef/src/Sef.Client/Sef.Client.csproj /sef/src/Sef.Client/
COPY backend/Pako.Tests/Pako.Tests.csproj Pako.Tests/
RUN dotnet restore

COPY backend/ .
COPY sef/ /sef/
RUN dotnet publish Pako.Api/Pako.Api.csproj -c Release -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish .

ENV ASPNETCORE_URLS=http://+:10000
EXPOSE 10000

ENTRYPOINT ["dotnet", "Pako.Api.dll"]
