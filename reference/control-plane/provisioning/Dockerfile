# The provisioning Job of the tenant chart, built in the cluster with `minikube -p cad image build`.
FROM mcr.microsoft.com/dotnet/sdk:11.0.100-alpine3.24 AS build
WORKDIR /src
COPY src/TenantProvisioner/TenantProvisioner.csproj src/TenantProvisioner/
RUN dotnet restore src/TenantProvisioner/TenantProvisioner.csproj
COPY src/ src/
RUN dotnet publish src/TenantProvisioner/TenantProvisioner.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/runtime:11.0.0-alpine3.24
WORKDIR /app
COPY --from=build /app .
USER 1654
ENTRYPOINT ["dotnet", "TenantProvisioner.dll"]
