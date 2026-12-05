# Only the files that decide package restore survive, so the restore layers below stay cached until one of them changes.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS projects
WORKDIR /src
COPY . .
RUN find . -type f ! -name '*.csproj' ! -name '*.props' ! -name global.json ! -name Bloom.slnx ! -name dotnet-tools.json ! -iname nuget.config ! -name '*.targets' ! -name packages.lock.json -delete && find . -type d -empty -delete

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG PROJECT
WORKDIR /src
COPY --from=projects /src .
# No cache mount: the packages must live in the layer so the registry cache carries them.
RUN dotnet restore "$PROJECT"
COPY . .
RUN dotnet publish "$PROJECT" -c Release --no-restore -o /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS app
ARG ASSEMBLY
RUN apt-get update && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /out .
ENV APP_DLL=${ASSEMBLY}.dll
ENTRYPOINT ["sh","-c","exec dotnet \"$APP_DLL\""]

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS migrate-build
WORKDIR /src
COPY --from=projects /src .
# No cache mount, same reason as in build.
RUN dotnet tool restore && \
    for svc in Identity Catalog Inventory Launch Order Payment Fulfillment Notification; do \
      dotnet restore "src/$svc/Bloom.$svc" || exit 1; \
    done
COPY . .
RUN for svc in Identity Catalog Inventory Launch Order Payment Fulfillment Notification; do \
      lower=$(echo "$svc" | tr A-Z a-z); \
      dotnet ef migrations bundle --project "src/$svc/Bloom.$svc" --configuration Release \
        --output "/bundles/$lower" --force || exit 1; \
    done

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS migrate
COPY --from=migrate-build /bundles /bundles
COPY deploy/docker/migrate.sh /migrate.sh
ENTRYPOINT ["/migrate.sh"]
