FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source

COPY ["TgChannelRecognize/TgChannelRecognize.csproj", "TgChannelRecognize/"]
COPY ["TgChannelLib/TgChannelLib.csproj", "TgChannelLib/"]
COPY ["TgChannelBackup/TgChannelBackup.Core/TgChannelBackup.Core.csproj", "TgChannelBackup/TgChannelBackup.Core/"]

RUN dotnet restore "TgChannelRecognize/TgChannelRecognize.csproj"

COPY TgChannelRecognize/ TgChannelRecognize/
COPY TgChannelLib/ TgChannelLib/
COPY TgChannelBackup/TgChannelBackup.Core/ TgChannelBackup/TgChannelBackup.Core/

WORKDIR /source/TgChannelRecognize
RUN dotnet publish TgChannelRecognize.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
RUN apt-get update \
 && apt-get install -y --no-install-recommends \
      tesseract-ocr tesseract-ocr-eng tesseract-ocr-rus ffmpeg \
 && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app .
ENTRYPOINT ["dotnet", "/app/TgChannelRecognize.dll"]
