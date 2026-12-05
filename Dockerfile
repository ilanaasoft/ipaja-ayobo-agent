# Build stage
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Copy project file and restore dependencies first for better layer caching
COPY ServerBot.csproj ./
RUN dotnet restore ServerBot.csproj

# Copy remaining source and publish
COPY . ./
RUN dotnet publish ServerBot.csproj -c Release -o /app/publish --no-restore

# Runtime stage
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

ENV ASPNETCORE_URLS=http://+:8080
ENV DOTNET_ENVIRONMENT=Production

EXPOSE 8080

COPY --from=build /app/publish ./

# Run as the built-in non-root user provided by the .NET runtime image
USER $APP_UID

ENTRYPOINT ["dotnet", "ServerBot.dll"]
