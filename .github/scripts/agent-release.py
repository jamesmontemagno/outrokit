"""Stamp and validate the release assets, or pin the marketplace after publication."""

import argparse
import json
import re
from pathlib import Path

PLUGIN = Path("plugin.json")
LAUNCH = Path("mcp.json")
REGISTRY = Path("src/Console/.mcp/server.json")
MARKETPLACE = Path(".github/plugin/marketplace.json")
PROJECT = Path("src/Console/PodcastMetadataGenerator.Console.csproj")
REPOSITORY = "jamesmontemagno/outrokit"
SERVER_NAME = "io.github.jamesmontemagno/outrokit"
VERSION = r"(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)"


def load(path):
    return json.loads(path.read_text(encoding="utf-8"))


def save(path, data):
    path.write_text(json.dumps(data, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


def assets(version, stamp=False):
    if not re.fullmatch(VERSION + r"(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?", version):
        raise ValueError(f"Invalid release version: {version}")
    plugin, launch, registry = map(load, (PLUGIN, LAUNCH, REGISTRY))
    server, package = launch["mcpServers"]["outrokit"], registry["packages"][0]
    args = ["dnx", f"OutroKit@{version}", "--verbosity", "quiet", "--yes", "--", "mcp"]
    project = PROJECT.read_text(encoding="utf-8")
    if stamp:
        plugin["version"] = registry["version"] = package["version"] = version
        server["args"] = args
        for path, data in zip((PLUGIN, LAUNCH, REGISTRY), (plugin, launch, registry)):
            save(path, data)
        PROJECT.write_text(re.sub(r"<PackageVersion>[^<]+</PackageVersion>",
                                  f"<PackageVersion>{version}</PackageVersion>", project), encoding="utf-8")
    elif (
        plugin["name"] != "outrokit"
        or plugin["version"] != version
        or server["type"] != "stdio" or server["command"] != "dotnet" or server["args"] != args
        or registry["name"] != SERVER_NAME or registry["version"] != version
        or not 1 <= len(registry["description"]) <= 100
        or f"<PackageVersion>{version}</PackageVersion>" not in project
        or len(registry["packages"]) != 1
        or package["registryType"] != "nuget" or package["identifier"] != "OutroKit" or package["version"] != version
        or package["transport"]["type"] != "stdio"
        or package["packageArguments"] != [{"type": "positional", "value": "mcp"}]
        or f"<!-- mcp-name: {SERVER_NAME} -->" not in Path("README.md").read_text(encoding="utf-8")
    ):
        raise ValueError(f"Agent assets do not match {version}. Stamp them in the release commit before tagging.")


def promote(version, tag, sha):
    if not re.fullmatch(VERSION, version) or tag not in (version, f"v{version}"):
        raise ValueError("The marketplace requires a matching stable release tag.")
    if not re.fullmatch(r"[a-f0-9]{40}", sha):
        raise ValueError("The marketplace requires the full release commit SHA.")

    marketplace = load(MARKETPLACE)
    entry = {
        "name": "outrokit",
        "description": "Use OutroKit's MCP tools and skills to prepare podcast and video episodes.",
        "version": version,
        "source": {"source": "github", "repo": REPOSITORY, "path": ".", "ref": tag, "sha": sha},
    }
    plugins = marketplace["plugins"]
    for index, previous in enumerate(plugins):
        if previous["name"] != "outrokit":
            continue
        if tuple(map(int, previous["version"].split("."))) > tuple(map(int, version.split("."))):
            print(f"Keeping newer marketplace version {previous['version']}.")
            return
        if previous["version"] == version and previous["source"]["sha"] != sha:
            raise ValueError("Refusing to repin an already published version to a different commit.")
        plugins[index] = entry
        break
    else:
        plugins.append(entry)
    save(MARKETPLACE, marketplace)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    for action in ("stamp", "check", "promote"):
        command = commands.add_parser(action)
        command.add_argument("version")
        if action == "promote":
            command.add_argument("tag")
            command.add_argument("sha")
    args = parser.parse_args()
    try:
        if args.command == "promote":
            promote(args.version, args.tag, args.sha)
        else:
            assets(args.version, stamp=args.command == "stamp")
    except (OSError, ValueError, KeyError) as error:
        parser.exit(1, f"Agent release: {error}\n")
