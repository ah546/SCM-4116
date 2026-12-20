FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY CopyService/CopyService.csproj CopyService/
RUN dotnet restore CopyService/CopyService.csproj
COPY CopyService/ CopyService/
RUN dotnet publish CopyService/CopyService.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish .
EXPOSE 5139 5140
USER $APP_UID
ENTRYPOINT ["dotnet", "CopyService.dll"]
