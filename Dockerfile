FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

COPY ["Directory.Build.targets", "./"]
COPY ["src/ArtCommission.Domain/ArtCommission.Domain.csproj", "src/ArtCommission.Domain/"]
COPY ["src/ArtCommission.Application/ArtCommission.Application.csproj", "src/ArtCommission.Application/"]
COPY ["src/ArtCommission.Infrastructure/ArtCommission.Infrastructure.csproj", "src/ArtCommission.Infrastructure/"]
COPY ["src/ArtCommission.API/ArtCommission.API.csproj", "src/ArtCommission.API/"]
RUN dotnet restore "src/ArtCommission.API/ArtCommission.API.csproj"

COPY . .
RUN dotnet publish "src/ArtCommission.API/ArtCommission.API.csproj" \
    --configuration Release \
    --output /app/publish \
    --no-restore \
    /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS final
WORKDIR /app
COPY --from=build /app/publish .

RUN mkdir -p /app/uploads /app/wwwroot/demo-uploads \
    && chown -R $APP_UID:$APP_UID /app/uploads /app/wwwroot

# Font for drawing the visible "AI REFERENCE" watermark on AI reference sketches (ImageSharp needs a system font)
# + OpenMP runtime for OpenCvSharp4.official.runtime.linux-x64.slim (SIFT + RANSAC forensic matching).
RUN apt-get update \
    && apt-get install -y --no-install-recommends \
        fonts-dejavu-core \
        libgomp1 \
    && rm -rf /var/lib/apt/lists/*

# Verify native OpenCvSharp Linux library has zero unresolved .so dependencies at image build time.
RUN test -f /app/runtimes/linux-x64/native/libOpenCvSharpExtern.so \
    && ldd /app/runtimes/linux-x64/native/libOpenCvSharpExtern.so \
    && ! ldd /app/runtimes/linux-x64/native/libOpenCvSharpExtern.so | grep -q "not found"

ENV ASPNETCORE_URLS=http://+:8080 \
    ASPNETCORE_ENVIRONMENT=Production
EXPOSE 8080

USER $APP_UID
ENTRYPOINT ["dotnet", "ArtCommission.API.dll"]
