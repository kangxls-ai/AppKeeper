$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    & java -jar (Join-Path $PSScriptRoot 'PigeonRelay.jar') @args
    if ($LASTEXITCODE -ne 0) { throw "Relay exited with code $LASTEXITCODE" }
} finally { Pop-Location }
