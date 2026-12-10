# ---------- build ----------------------------------------------------------
# Project files first so the restore layer is cached until a .csproj changes.
# Restore the host only: the image ships one executable, never the tests.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props .
COPY src/Providers/Providers.csproj                 src/Providers/
COPY src/Ledger/Ledger.csproj     src/Ledger/
COPY src/Service/Service.csproj   src/Service/
COPY src/SharedKernel/SharedKernel.csproj     src/SharedKernel/
COPY src/Domain/Domain.csproj                 src/Domain/
COPY src/Application/Application.csproj       src/Application/
RUN dotnet restore src/Service/Service.csproj
COPY . .
RUN dotnet publish src/Service -c Release -o /app --no-restore

# ---------- run ------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/aspnet:10.0
# Npgsql probes the Kerberos client on every connection open; the .NET 10 image lacks it.
RUN apt-get update \
 && apt-get install -y --no-install-recommends libgssapi-krb5-2 \
 && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "Service.dll"]
