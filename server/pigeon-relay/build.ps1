$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    New-Item -ItemType Directory -Force build/classes, build/dist | Out-Null
    & javac --release 21 -encoding UTF-8 -d build/classes src/PigeonRelay.java
    if ($LASTEXITCODE -ne 0) { throw 'Java compilation failed' }
    & jar --create --file build/dist/PigeonRelay.jar --main-class PigeonRelay -C build/classes .
    if ($LASTEXITCODE -ne 0) { throw 'JAR creation failed' }
    Copy-Item start.sh, start.ps1, start.cmd, README.md build/dist/
    Write-Output 'Built build/dist/PigeonRelay.jar'
} finally { Pop-Location }
