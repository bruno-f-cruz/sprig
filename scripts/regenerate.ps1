# Regenerates everything from the pydantic protocols: manifests, schemas, C# types and operators,
# the ComRx package (and the caches holding the old copy), the Bonsai environment, and the .bonsai workflows.
#   scripts/regenerate.ps1
$ErrorActionPreference = "Stop"

function Invoke-Step([string]$title, [scriptblock]$step) {
    Write-Host "== $title" -ForegroundColor Cyan
    & $step
    if ($LASTEXITCODE) { throw "$title failed (exit $LASTEXITCODE)" }
}

Push-Location (Join-Path $PSScriptRoot "..")
try {
    Invoke-Step "Python environment" { uv sync }
    Invoke-Step "Manifests, schemas, C# (build.py)" { uv run python scripts/build.py }
    Invoke-Step "Build ComRx and BonsaiHost" { dotnet build dotnet/ComRx.slnx -v q --nologo }

    # The package version stays fixed while iterating, so drop every cached copy before repacking.
    Invoke-Step "Pack ComRx" {
        $stale = @("dotnet/artifacts", (Join-Path $HOME ".nuget/packages/comrx")) + @(Get-ChildItem ".bonsai/Packages/ComRx.*" -Directory -ErrorAction SilentlyContinue)
        $stale | Where-Object { Test-Path $_ } | Remove-Item -Recurse -Force
        dotnet pack dotnet/ComRx/ComRx.csproj -c Release -v q --nologo
    }
    Invoke-Step "Compile Extensions as Bonsai does (C# 5)" { dotnet build examples/bonsai/Extensions.csproj -v q --nologo }
    Invoke-Step "Export .bonsai workflows" { dotnet/BonsaiHost/bin/Debug/net8.0/BonsaiHost export examples/bonsai }

    if (Test-Path ".bonsai/Bonsai.exe") {
        Invoke-Step "Reinstall Bonsai packages" { & .bonsai/Bonsai.exe --no-editor | Out-Null }
    } else {
        Write-Host "== Bonsai not installed; run .bonsai/setup.cmd to install it" -ForegroundColor Yellow
    }
}
finally {
    Pop-Location
}
