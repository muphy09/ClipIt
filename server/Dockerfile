FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY ClipServer.csproj *.cs ./
COPY wwwroot ./wwwroot
RUN dotnet publish -c Release -o /app
FROM mcr.microsoft.com/dotnet/aspnet:10.0
RUN apt-get update && apt-get install -y --no-install-recommends ffmpeg && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app .
ENV CLIPIT_STORAGE=/data
ENTRYPOINT ["dotnet", "ClipServer.dll"]
