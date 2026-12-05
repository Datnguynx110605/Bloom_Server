# CI speed-up Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** CI runs each test project as its own parallel job (about 3–3.5 min, no test dropped), and deploy's image builds reuse a cached package-restore layer.

**Architecture:** In `ci.yml` a discovery job feeds a matrix of test jobs, and a summary job named `build` gates on all of them. The Dockerfile restores packages from a project-files-only stage before copying the source. `deploy.yml` reads and writes a registry layer cache in ghcr.

**Tech Stack:** GitHub Actions, .NET 10 SDK (global.json), Docker BuildKit/buildx, ghcr.io.

**Spec:** `docs/superpowers/specs/2026-12-05-ci-speedup-design.md`

## Global Constraints

- Every `*.Tests.csproj` under `src/` runs in CI, including `src/E2E/Bloom.E2E.Tests` (it skips without `BLOOM_E2E_URL`).
- The job that gates "all tests passed" is named exactly `build` (planned required check).
- `deploy-checks`, the `on:` triggers and `permissions:` in ci.yml stay unchanged.
- The `app` and `migrate` Dockerfile stages stay unchanged. Build args `PROJECT`/`ASSEMBLY` and the targets `app`/`migrate` keep their names (deploy.yml uses them).
- Cache ref: `ghcr.io/$owner/bloom-<name>:buildcache`, with `mode=max` on `--cache-to`.
- Docker: never run `colima`. If the daemon is unreachable, stop and report. Remove every image, container and build cache you create (`docker buildx prune` for this builder, `docker rmi`).
- No changes under `doc/`.

## Review Focus

1. `projects` job fails or finds nothing → `test` is skipped → `build` must fail, not pass (skipped ≠ success).
2. One test job fails → the other jobs still finish (`fail-fast: false`) and `build` fails.
3. Restore layer: packages must be stored in the image layer (no `--mount=type=cache` on the restore RUN), or the registry cache cannot help on a fresh runner.
4. The pruning stage must keep `Directory.Build.props`, `Directory.Packages.props` (central package versions), `global.json` and `.config/dotnet-tools.json`. If any is missing, restore fails or resolves different versions.
5. `dotnet publish --no-restore` after `COPY . .`: the source copy must not overwrite the restored `obj/` (`.dockerignore` already excludes `**/obj`). Check that publish succeeds.

---

### Task 1: Parallel test matrix in ci.yml

**Files:**
- Modify: `.github/workflows/ci.yml` (the `build` job, lines 10–20)

**Interfaces:**
- Produces: jobs `projects` (output `list`: a JSON array of csproj paths), `test` (matrix over `list`), `build` (needs `test`, `if: always()`), and `deploy-checks` unchanged.

- [ ] **Step 1: Replace the `build` job with three jobs**
  - `projects`: `runs-on: ubuntu-latest`, `timeout-minutes: 5`, checkout, then one step with `id: find` that writes `list=$(find src -name '*.Tests.csproj' | sort | jq -R -s -c 'split("\n")[:-1]')` to `$GITHUB_OUTPUT`. The job's `outputs.list` comes from `steps.find.outputs.list`.
  - `test`: `needs: projects`, `timeout-minutes: 20`, `strategy: { fail-fast: false, matrix: { project: ${{ fromJSON(needs.projects.outputs.list) }} } }`, `name: test (${{ matrix.project }})`. Steps: checkout, `actions/setup-dotnet@v4` with `global-json-file: global.json`, then `dotnet test "${{ matrix.project }}" -c Release`.
  - `build`: `needs: test`, `if: always()`, `runs-on: ubuntu-latest`, `timeout-minutes: 5`, one step that runs `test "${{ needs.test.result }}" = success`, with a one-line comment saying it is the required check.
  - Keep the existing header comment and `deploy-checks` unchanged.

- [ ] **Step 2: Lint**

Run: `docker run --rm -v "$PWD":/repo -w /repo rhysd/actionlint:latest -color` then `docker rmi rhysd/actionlint:latest`
Expected: no findings for ci.yml.

- [ ] **Step 3: Check the discovery command locally**

Run: `find src -name '*.Tests.csproj' | sort | jq -R -s -c 'split("\n")[:-1]' | jq length`
Expected: `11`

- [ ] **Step 4: Run one matrix entry locally, the way CI will**

Run: `dotnet test src/Payment/Bloom.Payment.Tests/Bloom.Payment.Tests.csproj -c Release` (it uses Testcontainers, so it needs Docker; it's the fastest module at about 30s)
Expected: Passed, 0 failed. Record `docker images --format '{{.Repository}}:{{.Tag}}'` before the run, and afterwards remove every image and container the run added (Testcontainers pulls Postgres/Redis/RabbitMQ images).

- [ ] **Step 5: Commit**

```bash
git add .github/workflows/ci.yml
git commit -m "ci: run each test project as a parallel job; build gates on all of them"
```

### Task 2: Cached restore layer in Dockerfile, and registry cache in deploy.yml

**Files:**
- Modify: `deploy/docker/Dockerfile` (the `build` and `migrate-build` stages, plus a new `projects` stage first)
- Modify: `.github/workflows/deploy.yml` (the two `docker buildx build` commands)

**Interfaces:**
- Consumes: nothing from Task 1.
- Produces: Dockerfile targets `app` and `migrate`, unchanged for callers.

- [ ] **Step 1: Baseline. Build once**

Run first: `docker images --format '{{.Repository}}:{{.Tag}}'`, and record the list for Step 7. Then run: `docker build --target app --build-arg PROJECT=src/Payment/Bloom.Payment --build-arg ASSEMBLY=Bloom.Payment -t bloom-payment:t1 -f deploy/docker/Dockerfile .`
Expected: success. Note that the publish step re-runs after any source change (current behaviour).

- [ ] **Step 2: Restructure the Dockerfile**
  - New first stage `FROM mcr.microsoft.com/dotnet/sdk:10.0 AS projects`: `WORKDIR /src`, `COPY . .`, then `RUN find . -type f ! -name '*.csproj' ! -name '*.props' ! -name global.json ! -name Bloom.slnx ! -name dotnet-tools.json -delete`, with a one-line comment on why.
  - `build`: `COPY --from=projects /src .`, then `RUN dotnet restore "$PROJECT"` (no cache mount; one-line comment: the packages must live in the layer so the registry cache carries them), then `COPY . .`, then `RUN dotnet publish "$PROJECT" -c Release --no-restore -o /out`.
  - `migrate-build`: `COPY --from=projects /src .`, then a RUN with `dotnet tool restore` plus `dotnet restore "src/$svc/Bloom.$svc"` for the same 8 services, then `COPY . .`, then the existing bundle loop without its `dotnet restore` (keep `|| exit 1`). Drop the cache mount there too, for the same reason.

- [ ] **Step 3: Verify the restore layer is reused after a source edit**

Run: rebuild the Step 1 command as `:t2`; then append a blank line to `src/Payment/Bloom.Payment/Program.cs`, rebuild as `:t3` with `--progress=plain`, and `git checkout src/Payment/Bloom.Payment/Program.cs`.
Expected: both builds succeed. In the `:t3` output, the `dotnet restore` step shows `CACHED` and publish re-runs.

- [ ] **Step 4: Verify the migrate target**

Run: `docker build --target migrate -t bloom-migrate:t1 -f deploy/docker/Dockerfile .`
Expected: success. 8 bundles are built (the log shows each `migrations bundle`).

- [ ] **Step 5: Add the registry cache to deploy.yml**

On the service build, add `--cache-from "type=registry,ref=ghcr.io/$owner/bloom-$svc:buildcache" --cache-to "type=registry,ref=ghcr.io/$owner/bloom-$svc:buildcache,mode=max"`. Add the same on the migrate build with `bloom-migrate:buildcache`. Add one comment line: `mode=max` exports the build-stage layers, where the restored packages are.

- [ ] **Step 6: Lint**

Run the actionlint command from Task 1 Step 2.
Expected: no findings.

- [ ] **Step 7: Clean up Docker**

Run: `docker rmi bloom-payment:t1 bloom-payment:t2 bloom-payment:t3 bloom-migrate:t1`, then `docker builder prune -f`, then `docker image prune -f`. Also remove the pulled `mcr.microsoft.com/dotnet/sdk:10.0` and `aspnet:10.0` images if they were not in the list recorded in Step 1.
Expected: `docker images` shows nothing created by this task.

- [ ] **Step 8: Commit**

```bash
git add deploy/docker/Dockerfile .github/workflows/deploy.yml
git commit -m "build(docker): restore packages in a cached layer; deploy uses a ghcr layer cache"
```
