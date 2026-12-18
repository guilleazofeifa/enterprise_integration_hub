# One Dockerfile for every .NET service. Build from the repository root:
#   docker build -f infra/docker/Dockerfile --build-arg PROJECT=src/services/OrderService -t order-service .
# PROJECT is the folder holding <Name>.csproj; the assembly name is that folder's name.

ARG DOTNET_VERSION=10.0

FROM mcr.microsoft.com/dotnet/sdk:${DOTNET_VERSION} AS build
ARG PROJECT
WORKDIR /src
COPY Directory.Build.props ./
COPY src/ ./src/
RUN test -n "$PROJECT" || (echo "PROJECT build-arg is required" && exit 1)
RUN dotnet publish "$PROJECT" -c Release -o /app --no-self-contained -p:UseAppHost=false \
 && basename "$PROJECT" > /app/.assembly

FROM mcr.microsoft.com/dotnet/aspnet:${DOTNET_VERSION} AS runtime
WORKDIR /app
COPY --from=build /app ./
# The aspnet image ships a non-root "app" user (uid 1654); Kubernetes enforces runAsNonRoot.
USER app
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
ENTRYPOINT ["sh", "-c", "exec dotnet \"/app/$(cat /app/.assembly).dll\""]
