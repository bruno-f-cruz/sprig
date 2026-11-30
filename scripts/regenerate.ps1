# Regenerates everything from the specs: Python modules, C# types and operators (comrx generate), the ComRx and
# Bonsai.ComRx packages (and the caches holding the old copy), the Bonsai environment, and the .bonsai workflows.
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
    Invoke-Step "Generate code from specs (comrx generate)" { uv run comrx generate }
    Invoke-Step "Build ComRx, Bonsai.ComRx and the interop host" { dotnet build dotnet/ComRx.slnx -v q --nologo }

    # The package version stays fixed while iterating, so drop every cached copy before repacking.
    Invoke-Step "Pack ComRx and Bonsai.ComRx" {
        $stale = @("dotnet/artifacts") + @("comrx", "bonsai.comrx" | ForEach-Object { Join-Path $HOME ".nuget/packages/$_" }) +
                 @(Get-ChildItem ".bonsai/Packages/ComRx.*", ".bonsai/Packages/Bonsai.ComRx.*" -Directory -ErrorAction SilentlyContinue)
        $stale | Where-Object { Test-Path $_ } | Remove-Item -Recurse -Force
        dotnet pack dotnet/ComRx.slnx -c Release -v q --nologo
    }
    Invoke-Step "Compile Extensions as Bonsai does (C# 5)" { dotnet build examples/bonsai/Extensions.csproj -v q --nologo }
    Invoke-Step "Export .bonsai workflows" { dotnet/tests/ComRx.Interop/bin/Debug/net8.0/ComRx.Interop export examples/bonsai }

    if (Test-Path ".bonsai/Bonsai.exe") {
        Invoke-Step "Reinstall Bonsai packages" { & .bonsai/Bonsai.exe --no-editor | Out-Null }
    } else {
        Write-Host "== Bonsai not installed; run .bonsai/setup.cmd to install it" -ForegroundColor Yellow
    }
}
finally {
    Pop-Location
}
