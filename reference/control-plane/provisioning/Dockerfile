# The provisioning Job of the tenant chart, built in the cluster with `minikube -p cad image build`.
FROM mcr.microsoft.com/dotnet/sdk:11.0.100-alpine3.24@sha256:52556c0fb9d0f609ae9aeab9efeeba96f4acc2f7038f7696f2235ccbdbb8e290 AS build
WORKDIR /src
COPY src/TenantProvisioner/TenantProvisioner.csproj src/TenantProvisioner/
RUN dotnet restore src/TenantProvisioner/TenantProvisioner.csproj
COPY src/ src/
RUN dotnet publish src/TenantProvisioner/TenantProvisioner.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/runtime:11.0.0-alpine3.24@sha256:f79ce0f256d44492ac098aa861836d1a71b3b178019d7357cc6d1437f3ad78d1
# pg_dump and pg_restore for a move to another hub. The version is exact: both hubs need the same one, and the program
# refuses any other. Alpine keeps only its newest package, so a build that no longer finds this one fails, and says so.
RUN apk add --no-cache postgresql17-client=17.12-r0 && pg_dump --version && pg_restore --version
WORKDIR /app
COPY --from=build /app .
USER 1654
ENTRYPOINT ["dotnet", "TenantProvisioner.dll"]
