# Build the ifakFAST + SIMBA Docker image

The image contains ifakFAST (MediatorCore) and SIMBA# in one container. The ifakFAST Calc module
starts one SIMBA process per SIMBA calculation. The SIMBA license is **not** part of the image;
it is mounted at runtime (see `../example_run`).

## Prerequisites

- Linux or WSL2 with Docker (BuildKit/buildx, included in current Docker versions).
- **ifakFAST Linux x64 release package**, e.g. `Mediator_v2.6.0_Linux64.tar.gz`.
- **SIMBA Linux export**: the `DockerBin` folder created by SIMBA's `export_for_docker.bat`.

## Steps

1. Copy the ifakFAST package into this folder, keeping its name (`Mediator_*Linux64.tar.gz`,
   e.g. `Mediator_v2.6.0_Linux64.tar.gz`). There must be exactly one such file.
   The ifakFAST version for the image tag is read from `Version.txt` inside the archive.

2. Tell the build the SIMBA version (required) and where the SIMBA export is (copy the folder
   to `./DockerBin`, the default, or set `SIMBA_DOCKERBIN`), e.g. in a `.env` file in this folder:

   ```
   SIMBA_DOCKERBIN=/mnt/d/Simba/SIMBA_7/Docker/DockerBin
   SIMBA_VERSION=7.5.22
   BUILD_REV=1
   ```

   Windows line endings in `.env` are fine. Variables set on the command line take precedence.

3. Build:

   ```
   ./build.sh
   ```

   Result: `fast-simba:fast<ifakFAST version>-simba<SIMBA version>-rev<BUILD_REV>`
   (e.g. `fast2.6.0-simba7.5.22-rev1`) in the local Docker image store. No `latest` tag is created.
   Increase `BUILD_REV` when the image changes (e.g. Dockerfile or entrypoint) while the ifakFAST
   and SIMBA versions stay the same; reset it to 1 when one of those versions changes.

4. Test the image with `../example_run`: set `image:` in `../example_run/docker-compose.yml` to the
   tag from step 3 (e.g. `fast-simba:fast2.6.0-simba7.5.22-rev1`),
   put the SIMBA license there as `license_simba7.xml`, then
   run `docker compose up -d` and open http://localhost:8082. On the first start, a default
   configuration is copied into the empty `Config` folder.
   Put the license file in place **before** the first `docker compose up`: if it is missing, Docker
   creates an empty directory named `license_simba7.xml` instead. In that case stop the container,
   delete that directory, copy the license file and start again.

5. Optional: push to a registry (builds again and pushes only the versioned tag, never `latest`):

   ```
   REGISTRY=<registry/namespace> ./build.sh --push
   ```

## Settings

| Variable          | Meaning                                  | Default          |
|-------------------|------------------------------------------|------------------|
| `SIMBA_DOCKERBIN` | SIMBA `DockerBin` folder                 | `./DockerBin`    |
| `SIMBA_VERSION`   | SIMBA version for tag and labels         | required         |
| `BUILD_REV`       | image build revision for tag and labels  | `1`              |
| `REGISTRY`        | registry/namespace, required for `--push`| none             |
| `IMAGE_NAME`      | image name                               | `fast-simba`     |

`Mediator_*Linux64.tar.gz`, `DockerBin/`, `.env` and `PUBLISH.md` are excluded by `.gitignore`.
Only `Dockerfile`, `entrypoint.sh` and the tar archive are sent to the build (see `.dockerignore`);
the SIMBA folder is passed separately as the named build context `simba`.
