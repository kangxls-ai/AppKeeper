#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
mkdir -p build/classes build/dist
javac --release 21 -encoding UTF-8 -d build/classes src/PigeonRelay.java
jar --create --file build/dist/PigeonRelay.jar --main-class PigeonRelay -C build/classes .
cp start.sh start.ps1 start.cmd README.md build/dist/
echo "Built build/dist/PigeonRelay.jar"
