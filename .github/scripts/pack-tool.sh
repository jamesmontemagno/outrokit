#!/usr/bin/env bash
# Packs the console app as two NuGet tool packages and checks their commands and bundled skills:
#   OutroKit                  the app, with the command "outrokit"
#   PodcastMetadataGenerator  the same app under its original ID and command, which tells
#                             people to move to OutroKit
#
# Usage: pack-tool.sh <output-directory> [version]
set -euo pipefail

output="${1:?Usage: pack-tool.sh <output-directory> [version]}"
version="${2:-}"
project="src/Console/PodcastMetadataGenerator.Console.csproj"
python="${PYTHON:-python3}"

version_arguments=()
if [ -n "$version" ]; then
  "$python" .github/scripts/agent-release.py check "$version"
  version_arguments=("-p:Version=$version" "-p:PackageVersion=$version")
else
  version="$(sed -nE 's|.*<PackageVersion>([^<]+)</PackageVersion>.*|\1|p' "$project")"
  "$python" .github/scripts/agent-release.py check "$version"
fi

mkdir -p "$output"
output="$(cd "$output" && pwd)"

dotnet pack "$project" --configuration Release --output "$output" ${version_arguments[@]+"${version_arguments[@]}"}
dotnet pack "$project" --configuration Release --output "$output" -p:LegacyPackage=true ${version_arguments[@]+"${version_arguments[@]}"}

"$python" .github/scripts/verify-tool-packages.py "$output" "$version"
