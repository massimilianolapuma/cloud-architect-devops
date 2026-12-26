# tenant-manager image, built in the cluster with `minikube -p cad image build`.
FROM mcr.microsoft.com/dotnet/sdk:11.0.100-alpine3.24 AS build
WORKDIR /src
COPY src/TenantManager.Api/TenantManager.Api.csproj src/TenantManager.Api/
RUN dotnet restore src/TenantManager.Api/TenantManager.Api.csproj
COPY src/ src/
RUN dotnet publish src/TenantManager.Api/TenantManager.Api.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:11.0.0-alpine3.24
# git and GnuPG: the GitOps writer runs the git command line and signs every commit.
RUN apk add --no-cache git gnupg && git --version && gpg --version | head -n1
WORKDIR /app
COPY --from=build /app .
USER 1654
ENTRYPOINT ["dotnet", "TenantManager.Api.dll"]
