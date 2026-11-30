# Opens examples/bonsai/fip_server.bonsai in Bonsai (started) and drives it from an interactive Python client.
#   scripts/demo.ps1             Bonsai editor, visible
#   scripts/demo.ps1 -Headless   Bonsai without the editor, minimized
param([switch]$Headless)

Push-Location (Join-Path $PSScriptRoot "..")
try {
    if (!(Test-Path ".bonsai/Bonsai.exe")) { & .bonsai/setup.ps1 }

    $bonsaiArgs = @("examples/bonsai/fip_server.bonsai", "--start")
    $window = "Normal"
    if ($Headless) { $bonsaiArgs += "--no-editor"; $window = "Minimized" }
    Start-Process ".bonsai/Bonsai.exe" -ArgumentList $bonsaiArgs -WindowStyle $window | Out-Null

    uv run python scripts/fip_interactive.py
}
finally {
    # Bonsai.exe relaunches itself, so stop every Bonsai process running this workflow.
    Get-CimInstance Win32_Process -Filter "Name = 'Bonsai.exe'" |
        Where-Object { $_.CommandLine -like "*fip_server.bonsai*" } |
        ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
    Pop-Location
}
