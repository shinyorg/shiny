#!/usr/bin/env bash
# Publishes the trim tests the way a Blazor WebAssembly app is published (fully trimmed) and runs them.
# Usage: tests/Shiny.TrimTests/run.sh [--no-reflection] [name filters...]     e.g. run.sh Gamepad "BLE:"
#   --no-reflection  publishes with reflection-based System.Text.Json off (JsonSerializerIsReflectionEnabledByDefault=
#                    false), the default of a trimmed WebAssembly app that isn't Blazor (a MAUI browser head). The fake
#                    JSRuntimes then resolve only primitives, as such a host does: every other payload type must come
#                    through the module's own generated context. Only BLE and Core are reflection-free so far:
#                    run.sh --no-reflection "BLE:" "Core "
set -euo pipefail

cd "$(dirname "$0")"
out="bin/trimtests"
props=()
if [[ "${1:-}" == "--no-reflection" ]]; then
    shift
    out="bin/trimtests-noreflection"
    props=(-p:JsonSerializerIsReflectionEnabledByDefault=false)
fi

rm -rf "$out"
# The JSON reflection switch is applied when the app is trimmed, and the trimmer's incremental check doesn't see a
# property change: without a clean intermediate folder one mode silently reuses the other's trimmed assemblies
rm -rf obj/Release
# GeneratePackageOnBuild=false: this rebuilds the referenced src/ projects in Release, which otherwise pack an
# unversioned 0.0.0-dev .nupkg into src/*/bin/Release - where release.yml collects the packages it pushes
dotnet publish -c Release -o "$out" -nologo -clp:ErrorsOnly -p:GeneratePackageOnBuild=false ${props[@]+"${props[@]}"}
"$out/Shiny.TrimTests" "$@"
