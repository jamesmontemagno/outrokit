"""Verify both NuGet tool archives and an isolated dnx launch of the MCP server."""

import json
import os
import queue
import signal
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET
from threading import Thread
from pathlib import Path
from zipfile import ZipFile


def check_package(feed, version, package_id, command, legacy):
    skills = {path.as_posix(): path.read_bytes() for path in Path("skills").rglob("*") if path.is_file()}
    if not any(path.count("/") == 2 and path.endswith("/SKILL.md") for path in skills):
        raise RuntimeError("No agent skills found under skills/<name>/SKILL.md.")
    with ZipFile(feed / f"{package_id}.{version}.nupkg") as package:
        names = package.namelist()
        nuspec = ET.fromstring(package.read(f"{package_id}.nuspec")).find("{*}metadata")
        if (nuspec.findtext("{*}id"), nuspec.findtext("{*}version")) != (package_id, version):
            raise RuntimeError(f"Incorrect NuGet identity for {package_id} {version}.")
        package_types = {entry.get("name") for entry in nuspec.findall("{*}packageTypes/{*}packageType")}
        expected = {"DotnetTool"} if legacy else {"DotnetTool", "McpServer"}
        if package_types != expected:
            raise RuntimeError(f"{package_id} package types: expected {expected}, found {package_types}.")
        (app,) = (path for path in names if path.endswith("/outrokit.dll"))
        app_dir = app.rsplit("/", 1)[0]
        settings = ET.fromstring(package.read(f"{app_dir}/DotnetToolSettings.xml"))
        if settings.find("./Commands/Command").get("Name") != command:
            raise RuntimeError(f"{package_id} must install the '{command}' command.")
        if (f"{app_dir}/renamed-package.txt" in names) != legacy:
            raise RuntimeError(f"{package_id} has an incorrect legacy marker.")
        if {path: package.read(path) for path in names if path.startswith("skills/") and not path.endswith("/")} != skills:
            raise RuntimeError(f"{package_id} skills do not match the repository.")
        manifest_path = ".mcp/server.json"
        if legacy:
            if manifest_path in names:
                raise RuntimeError("The legacy NuGet tool must not advertise a second MCP server.")
        elif package.read(manifest_path) != (Path("src/Console") / manifest_path).read_bytes():
            raise RuntimeError("The packed MCP Registry manifest differs from the release source.")
    print(f"Verified package identity, command and skills for {package_id} {version}.")


def kill_tree(process):
    """Stop the launcher and the OutroKit child it started, so a stalled child cannot keep stdout open."""
    if process.poll() is not None:
        return
    if os.name == "nt":
        subprocess.run(["taskkill", "/T", "/F", "/PID", str(process.pid)], capture_output=True, check=False)
    else:
        try:
            os.killpg(process.pid, signal.SIGKILL)
        except ProcessLookupError:
            pass
    process.wait(timeout=10)


def smoke_launcher(feed, version):
    launch = json.loads(Path("mcp.json").read_text(encoding="utf-8"))["mcpServers"]["outrokit"]
    args = launch["args"]
    if args[1] != f"OutroKit@{version}":
        raise RuntimeError("Plugin launcher must use the packed tool version.")
    with tempfile.TemporaryDirectory(prefix="outrokit-mcp-smoke-") as home:
        env = dict(os.environ, **launch["env"])
        env.update(DOTNET_CLI_HOME=home, NUGET_PACKAGES=str(Path(home) / "packages"))
        with subprocess.Popen(
            [launch["command"], *args[:2], "--source", str(feed), *args[2:]],
            env=env, stdin=subprocess.PIPE, stdout=subprocess.PIPE, encoding="utf-8",
            start_new_session=os.name != "nt",
        ) as process:
            lines = queue.Queue()
            Thread(target=lambda: [lines.put(line) for line in process.stdout], daemon=True).start()

            def send(message):
                process.stdin.write(json.dumps({"jsonrpc": "2.0", **message}) + "\n")
                process.stdin.flush()

            def receive(expected_id):
                try:
                    line = lines.get(timeout=60)
                except queue.Empty:
                    raise RuntimeError(f"No response {expected_id} from the packaged server within 60 seconds.") from None
                response = json.loads(line)
                if response.get("id") != expected_id or "error" in response:
                    raise RuntimeError(f"Unexpected protocol response: {line}")
                return response["result"]

            try:
                send({"id": 1, "method": "initialize", "params": {
                    "protocolVersion": "2025-11-25", "capabilities": {},
                    "clientInfo": {"name": "packaged-smoke", "version": "1"},
                }})
                info = receive(1)["serverInfo"]
                if (info["name"], info["version"]) != ("outrokit", version):
                    raise RuntimeError(f"The packaged launcher started the wrong server: {info}")
                send({"method": "notifications/initialized"})
                send({"id": 2, "method": "tools/call", "params": {"name": "outrokit_models_list", "arguments": {}}})
                if not receive(2)["structuredContent"]["success"]:
                    raise RuntimeError("The packaged server did not return the model catalog.")
                process.stdin.close()
                if process.wait(timeout=10) != 0:
                    raise RuntimeError(f"Server exited with {process.returncode}")
            finally:
                kill_tree(process)
    print(f"Verified the pinned OutroKit {version} MCP package launcher.")


if __name__ == "__main__":
    feed, version = Path(sys.argv[1]).resolve(), sys.argv[2]
    check_package(feed, version, "OutroKit", "outrokit", legacy=False)
    check_package(feed, version, "PodcastMetadataGenerator", "podcast-metadata-generator", legacy=True)
    smoke_launcher(feed, version)
