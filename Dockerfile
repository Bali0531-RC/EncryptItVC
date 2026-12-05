FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Packages.props ./
COPY src/EncryptItVC.Core src/EncryptItVC.Core
COPY src/EncryptItVC.Server src/EncryptItVC.Server
RUN dotnet publish src/EncryptItVC.Server -c Release -o /out

FROM mcr.microsoft.com/dotnet/runtime:10.0
WORKDIR /app
COPY --from=build /out .
# Account database, channels and the TLS certificate live here - mount a volume.
VOLUME /app/data
EXPOSE 7777/tcp 7778/udp
ENTRYPOINT ["dotnet", "EncryptItVC.Server.dll"]
