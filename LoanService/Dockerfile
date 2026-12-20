FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY CopyService/Protos/copy.proto CopyService/Protos/copy.proto
COPY LoanService/LoanService.csproj LoanService/
RUN dotnet restore LoanService/LoanService.csproj
COPY LoanService/ LoanService/
RUN dotnet publish LoanService/LoanService.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "LoanService.dll"]
