# syntax=docker/dockerfile:1

FROM mcr.microsoft.com/dotnet/sdk:10.0-alpine AS build
WORKDIR /repo
COPY global.json Directory.Build.props ./
COPY src/NextCueX.Core/*.csproj src/NextCueX.Core/packages.lock.json src/NextCueX.Core/
COPY src/NextCueX.Infrastructure/*.csproj src/NextCueX.Infrastructure/packages.lock.json src/NextCueX.Infrastructure/
COPY src/NextCueX.Host/*.csproj src/NextCueX.Host/packages.lock.json src/NextCueX.Host/
RUN dotnet restore src/NextCueX.Host --locked-mode
COPY src/ src/
COPY brand/chatgpt/icon.png brand/chatgpt/icon-dark.png brand/chatgpt/
ARG VERSION=0.0.0
RUN dotnet publish src/NextCueX.Host --configuration Release --no-restore -p:Version=$VERSION --output /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0-alpine
# 基底映像不含時區資料，缺少時無法換算 Asia/Taipei。健康檢查使用內建的 BusyBox wget。
RUN apk add --no-cache tzdata \
    && install -d -o "$APP_UID" -g "$APP_UID" -m 700 /data /backups /keys
WORKDIR /app
COPY --from=build /app ./
# 容器內須監聽所有介面，對外只由 Compose 發布到 127.0.0.1。
ENV Urls=http://0.0.0.0:5180 \
    ASPNETCORE_HTTP_PORTS= \
    DOTNET_EnableDiagnostics=0 \
    NextCueX__DatabasePath=/data/nextcuex.db \
    NextCueX__BackupPath=/backups \
    NextCueX__KeyPath=/keys
USER $APP_UID
EXPOSE 5180
ENTRYPOINT ["dotnet", "NextCueX.Host.dll"]
