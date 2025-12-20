FROM mcr.microsoft.com/dotnet/sdk:10.0-alpine AS build
WORKDIR /src
COPY . .
# 更新 apk 源（可选，加速安装）
RUN apk update && apk upgrade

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
RUN dotnet restore
RUN cd src/SharpForward && dotnet publish -c Release -o /output

FROM alpine:3.23.2 AS final
WORKDIR /app
COPY --from=build /output/publish/SharpForward .
# COPY --from=build /output/publish/SharpForward.dSYM .
ENTRYPOINT ["./SharpForward"]