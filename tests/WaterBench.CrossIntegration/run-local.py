#!/usr/bin/env python3
"""Run the real BE/Kiosk HTTP integration against a disposable local PostgreSQL.

Requires .NET 8 and PostgreSQL 16 binaries. No existing database or hardware is used.
"""
from __future__ import annotations

import argparse
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import time


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--postgres-bin", type=Path, required=True)
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--backend", type=Path, required=True,
                        help="Checkout of the compatible CrabSenseBE commit")
    args = parser.parse_args()
    project = Path(__file__).resolve().parent
    backend = args.backend.resolve()
    if not (backend / "src/CrabSenseBE.Api/CrabSenseBE.Api.csproj").is_file():
        parser.error("--backend must point to the CrabSenseBE repository")
    binaries = {name: args.postgres_bin.resolve() / name
                for name in ("initdb", "postgres", "pg_isready", "psql")}
    if not all(path.is_file() for path in binaries.values()):
        parser.error("--postgres-bin must contain initdb, postgres, pg_isready and psql")
    root = Path(tempfile.mkdtemp(prefix="crabsense-wf04-postgres-"))
    process = None
    try:
        subprocess.run([str(binaries["initdb"]), "-D", str(root / "data"),
                        "--auth=trust", "--username=postgres", "--encoding=UTF8", "--locale=C"],
                       check=True, stdout=subprocess.DEVNULL)
        with (root / "server.log").open("w+") as log:
            process = subprocess.Popen([str(binaries["postgres"]), "-D", str(root / "data"),
                                        "-p", "55439", "-F", "-h", "127.0.0.1",
                                        "-c", "unix_socket_directories="], stdout=log, stderr=log)
            ready = False
            for _ in range(100):
                if process.poll() is not None:
                    break
                result = subprocess.run([str(binaries["pg_isready"]), "-h", "127.0.0.1",
                                         "-p", "55439", "-U", "postgres"],
                                        stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
                if result.returncode == 0:
                    ready = True
                    break
                time.sleep(0.1)
            if not ready:
                log.seek(0)
                raise RuntimeError("Disposable PostgreSQL did not start:\n" + log.read())
            subprocess.run([str(binaries["psql"]), "-X", "-v", "ON_ERROR_STOP=1",
                            "-h", "127.0.0.1", "-p", "55439", "-U", "postgres", "-d", "postgres",
                            "-c", "CREATE ROLE water_bench_ci WITH LOGIN CREATEDB PASSWORD 'water-bench-ci-only';",
                            "-c", "CREATE DATABASE water_bench_ci OWNER water_bench_ci;"], check=True)
            env = dict(os.environ)
            env["MSBUILDDISABLENODEREUSE"] = "1"
            env["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0"
            env["WATER_BENCH_CI_DB"] = (
                "Host=127.0.0.1;Port=55439;Database=water_bench_ci;"
                "Username=water_bench_ci;Password=water-bench-ci-only")
            command = [args.dotnet, "test", str(project / "WaterBench.CrossIntegration.csproj"),
                       "-c", "Release", "-m:1", "-p:BuildInParallel=false",
                       "-p:RestoreDisableParallel=true", "-p:UseSharedCompilation=false",
                       "-p:EnableSensorDiagnosticIntegration=true",
                       "-p:WaterBenchBackendProject=" + str(backend / "src/CrabSenseBE.Api/CrabSenseBE.Api.csproj"),
                       "--logger", "trx;LogFileName=water-bench-cross.trx",
                       "--results-directory", str(project.parent.parent / "TestResults/WaterBench")]
            return subprocess.run(command, env=env, cwd=project.parent.parent).returncode
    finally:
        if process is not None and process.poll() is None:
            process.terminate()
            try:
                process.wait(timeout=20)
            except subprocess.TimeoutExpired:
                process.kill()
                process.wait()
        shutil.rmtree(root, ignore_errors=True)


if __name__ == "__main__":
    raise SystemExit(main())
