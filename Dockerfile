FROM mcr.microsoft.com/dotnet/sdk:10.0-alpine AS build
WORKDIR /src
COPY . .
RUN dotnet restore
RUN cd src/SharpForward && dotnet publish -c Release -o /output

FROM alpine:3.23.2 AS final
WORKDIR /app
COPY --from=build /output/SharpForward .
ENTRYPOINT ["SharpForward"]