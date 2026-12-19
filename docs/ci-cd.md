# CI/CD with GitHub Actions and Docker

The workflow is `.github/workflows/ci.yml`. It runs the same checks you would run by hand, on every pull request, so `develop` stays green, and
publishes the Docker images when something is merged. Nothing in it touches Azure.

## What runs, and when
| Job | Does | Runs on |
|---|---|---|
| **Build and test** | `dotnet build` (warnings are errors, so this is also the static analysis) and the 3 test projects | PR and push |
| **Vulnerable packages** | `dotnet list package --vulnerable --include-transitive`; fails if anything is found | PR and push |
| **Validate Helm and Bicep** | `helm lint` + `helm template` for each service; `az bicep build` for each Bicep file | PR and push |
| **Image *name*** (5 in parallel) | Builds the image with the production Dockerfile, starts it and probes it (`smoke.sh`) | PR and push |
| **Publish *name*** | Pushes the image to GitHub Container Registry | **push to `develop` / `master` only**, after all of the above passed |

A pull request never publishes anything. Merge to `develop` publishes `:develop` and `:sha-<commit>`; merge to `master` publishes `:latest` and
`:sha-<commit>`. Images land in `ghcr.io/<owner>/<repo>/<service>` (the first push creates the package; make it visible under the repository's Packages).

## Why the image check starts the container
Building an image only proves the Dockerfile compiles. Starting it proves the things that break in Kubernetes: it runs as the non-root user, works
with a **read-only filesystem**, reads settings from environment variables and answers `/health/live` and `/health/ready`. `infra/docker/smoke.sh`
does exactly that and you can run it yourself:

```bash
docker build -f infra/docker/Dockerfile --build-arg PROJECT=src/services/OrderService -t hub/order-service:local .
infra/docker/smoke.sh hub/order-service:local
```
It cannot prove the service reaches Cosmos or Service Bus: that is what `docker-compose` (next step) is for.

## Reproducing CI on your machine
```bash
dotnet build EnterpriseIntegrationHub.slnx -c Release
dotnet test tests/Hub.Services.IntegrationTests -c Release --no-build
helm lint infra/helm/hub-service -f infra/helm/values/dev.yaml -f infra/helm/values/order-service.yaml --set serviceAccount.clientId=x --set global.imageRegistry=r.example --set global.cosmosEndpoint=https://c.example --set global.serviceBusNamespace=sb.example
az bicep build --file infra/aks/main.bicep --stdout > /dev/null
```
To check the workflow file itself without pushing: `docker run --rm -v "$PWD:/repo" -w /repo rhysd/actionlint:latest`.

## Decisions worth knowing
- **GitHub Actions, not Azure DevOps.** The repository and its pull requests are on GitHub; PLAN.md's Azure DevOps pipeline would need a second system.
- **`GITHUB_TOKEN` instead of a stored password** for the registry. Only the publish job has `packages: write`; every other job is read-only.
- **Image tags are immutable `sha-<commit>`** plus a moving `develop` / `latest`. Deploy by sha so you always know what is running.
- **Build cache** (`type=gha`) keeps rebuilds fast; the cache is per image so one service's change does not rebuild the rest.
- **Dependabot** (`.github/dependabot.yml`) opens weekly update PRs for NuGet, the base images and the actions themselves; each goes through this workflow.
- **Actions are pinned by major version** (`@v4`). Pinning by commit hash is stricter; consider it before publishing to a shared registry.

## Not done yet
- **Azure Functions images** (Callback, File Processing) need the Functions base image and are not built here.
- **Image scanning** (Trivy or similar) is not part of the workflow; only NuGet dependencies are scanned.
- **Deploying** (`helm upgrade` to AKS) is not automated; it comes after the first manual deployment works.
- The Helm chart expects `<registry>/hub/<service>`; GHCR paths are `<owner>/<repo>/<service>`, so pass `--set image.repository=<owner>/<repo>/<service>` when deploying from GHCR.
- Branch protection (require the CI checks before merging) is a repository setting, not code: enable it under Settings > Branches.
