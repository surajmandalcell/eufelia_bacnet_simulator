FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source
COPY Directory.Build.props .
COPY src/ src/
RUN dotnet publish src/Eufelia.BacnetSimulator -c Release --no-self-contained -o /out

FROM mcr.microsoft.com/dotnet/runtime:10.0
WORKDIR /app
COPY --from=build /out/ .
USER app
EXPOSE 47808/udp 8425/tcp
ENTRYPOINT ["dotnet", "eufelia-fieldnode.dll"]
