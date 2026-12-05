# CI speed-up: parallel test jobs and cached image builds

Date: 2026-12-05 · Size: small change (bounded) · Branch: `feat/ci-speedup` (cut from `fix/ci-triggers`, PR into `main`)

## Intent

CI takes about 7m51s, and 86% of that is tests (6m26s, two modules at a time). Make CI faster **without dropping a single test**, and make deploy's image builds stop redoing work that has not changed.

Measured in the last PR run: the slowest test module (Order) took 1m40s, and most take 1–1.5m. Restore takes 11s and build 46s.

## Goals / non-goals / anti-goals

- Goal: CI wall time about 3–3.5 min. Image builds reuse package restore when no project file changed.
- Goal: a branch-protection check named `build` keeps meaning "all tests passed".
- Non-goal: changing tests, the test framework or deploy logic; turning deploy.yml back on.
- Anti-goal: a test project, existing or added later, that silently does not run in CI.

## Approaches (chosen by the owner)

| Part | Options | Picked |
|---|---|---|
| Test list | discovered by a first job · hard-coded matrix · 3–4 sharded groups | **discovered**: new test projects run without editing ci.yml; hard-coding risks the anti-goal; sharding is slower and buys nothing on a public repo |
| Restore layer | pruning stage that keeps only project files · one `COPY` per csproj | **pruning stage**: keeps working as projects are added |
| Cache store | registry cache in ghcr · GitHub Actions cache (`type=gha`) | **ghcr**: no 10 GB repo limit, and deploy already logs in to ghcr |
| Dockerfile change | — | **approved by the owner** (CLAUDE.md requires that) |

## Design

### ci.yml

- `projects` job: checkout, `find src -name '*.Tests.csproj' | sort`, emitted as a JSON array output.
- `test` job: `needs: projects`, `strategy.fail-fast: false` (every failing module shows), `matrix.project: fromJSON(...)`. Steps: checkout, setup-dotnet (global.json), `dotnet test <project> -c Release`. The E2E project stays in the list: building it is the only check that it compiles (it skips without `BLOOM_E2E_URL`). Every non-test project is referenced by at least one test project, so all code is still compiled.
- `build` job (keeps the required-check name): `needs: test`, `if: always()`, fails unless `needs.test.result == 'success'`. If `projects` fails, `test` is skipped, so `build` fails too.
- `deploy-checks`: unchanged. Triggers and permissions: unchanged. deploy.yml's `workflow_run` on `ci` still sees one conclusion for the whole workflow.

### deploy/docker/Dockerfile

- New `projects` stage: copy the repo, delete every file except `*.csproj`, `*.props`, `global.json`, `Bloom.slnx` and `.config/dotnet-tools.json`.
- `build` stage: `COPY --from=projects`, `dotnet restore "$PROJECT"`, then `COPY . .` and `dotnet publish --no-restore`. The NuGet cache mount is dropped from restore on purpose: the packages must live **in the layer** for a layer cache on a fresh runner to help.
- `migrate-build` stage: the same pattern: `dotnet tool restore` plus restore of the 8 services in a layer before `COPY . .`, then the bundle loop as today.
- `app` and `migrate` stages: unchanged.

### deploy.yml

- Each `docker buildx build` (services and migrate) gains `--cache-from type=registry,ref=ghcr.io/$owner/bloom-<name>:buildcache` and `--cache-to type=registry,ref=…:buildcache,mode=max`. `mode=max` is needed so the build-stage layers (where the packages are) get exported.

## Verification

- CI: the PR run shows one `test (<project>)` job per test project (11), `build` green, and the wall time recorded.
- Dockerfile: a local `docker build --target app` for one service, then a second build after editing a `.cs` file shows the restore step `CACHED`; the same for `--target migrate`. Remove all images afterwards.
- deploy.yml cache flags cannot be exercised while deploy is disabled: checked by review and `actionlint` if available.

## Left to the builder

The job names' display format, step names, and how the JSON array is produced (`jq` is on the runner).
