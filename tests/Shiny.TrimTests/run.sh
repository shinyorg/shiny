#!/usr/bin/env bash
# Publishes the trim tests the way a Blazor WebAssembly app is published (fully trimmed) and runs them.
# Usage: tests/Shiny.TrimTests/run.sh [name filter]     e.g. run.sh Gamepad
set -euo pipefail

cd "$(dirname "$0")"
out="bin/trimtests"

rm -rf "$out"
# GeneratePackageOnBuild=false: this rebuilds the referenced src/ projects in Release, which otherwise pack an
# unversioned 0.0.0-dev .nupkg into src/*/bin/Release - where release.yml collects the packages it pushes
dotnet publish -c Release -o "$out" -nologo -clp:ErrorsOnly -p:GeneratePackageOnBuild=false
"$out/Shiny.TrimTests" "$@"
