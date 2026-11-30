# Regenerates everything from the specs: Python modules, C# types and operators (sprig generate), the BFC.Sprig and
# BFC.Sprig.Bonsai packages (and the caches holding the old copy), the Bonsai environment, and the .bonsai workflows.
#   scripts/regenerate.ps1
$ErrorActionPreference = "Stop"

function Invoke-Step([string]$title, [scriptblock]$step) {
    Write-Host "== $title" -ForegroundColor Cyan
    & $step
    if ($LASTEXITCODE) { throw "$title failed (exit $LASTEXITCODE)" }
}

Push-Location (Join-Path $PSScriptRoot "..")
try {
    Invoke-Step "Python environment" { uv sync --all-extras }
    Invoke-Step "Generate code from specs (sprig generate)" { uv run sprig generate }
    Invoke-Step "Build Sprig, Bonsai.Sprig and the interop host" { dotnet build dotnet/Sprig.slnx -v q --nologo }

    # The package version stays fixed while iterating, so drop every cached copy before repacking.
    Invoke-Step "Pack BFC.Sprig and BFC.Sprig.Bonsai" {
        $stale = @("dotnet/artifacts") + @("bfc.sprig", "bfc.sprig.bonsai" | ForEach-Object { Join-Path $HOME ".nuget/packages/$_" }) +
                 @(Get-ChildItem ".bonsai/Packages/BFC.Sprig.*" -Directory -ErrorAction SilentlyContinue)
        $stale | Where-Object { Test-Path $_ } | Remove-Item -Recurse -Force
        dotnet pack dotnet/Sprig.slnx -c Release -v q --nologo
    }
    Invoke-Step "Compile Extensions as Bonsai does (C# 5)" { dotnet build examples/bonsai/Extensions.csproj -v q --nologo }
    Invoke-Step "Export .bonsai workflows" { dotnet/tests/Sprig.Interop/bin/Debug/net8.0/Sprig.Interop export examples/bonsai }

    if (Test-Path ".bonsai/Bonsai.exe") {
        Invoke-Step "Reinstall Bonsai packages" { & .bonsai/Bonsai.exe --no-editor | Out-Null }
    } else {
        Write-Host "== Bonsai not installed; run .bonsai/setup.cmd to install it" -ForegroundColor Yellow
    }
}
finally {
    Pop-Location
}
