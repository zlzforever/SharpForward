FROM mcr.microsoft.com/dotnet/sdk:10.0-alpine AS build
WORKDIR /src

# 安装 Native AOT 必需依赖
RUN apk add --no-cache \
    clang \
    gcc \
    g++ \
    musl-dev \
    zlib-dev \
    icu-dev \
    build-base \
    libstdc++ \
    libgcc

# 先复制项目文件并还原依赖，利用 Docker 层缓存加速后续构建
COPY src/SharpForward/SharpForward.csproj src/SharpForward/
RUN dotnet restore src/SharpForward/SharpForward.csproj

# 复制源码并发布 Native AOT 输出
COPY src/SharpForward/ src/SharpForward/
RUN dotnet publish src/SharpForward/SharpForward.csproj -c Release -o /output --no-restore

FROM mcr.microsoft.com/dotnet/runtime-deps:10.0-alpine AS final
WORKDIR /app
COPY --from=build /output/SharpForward .
EXPOSE 9838
USER $APP_UID
ENTRYPOINT ["./SharpForward"]
