# Build stage
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY . .
ARG VERSION=""
RUN dotnet publish -c Release -o /app/out ${VERSION:+-p:Version=$VERSION}

# Runtime stage
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app/out .
COPY BadgeFed/init.sql .

EXPOSE 8080
ENTRYPOINT ["dotnet", "BadgeFed.dll"]