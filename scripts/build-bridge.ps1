param(
    [string]$ApiDir = "C:\Program Files\Siemens\Automation\Portal V20\PublicAPI\V20",
    [int]$Port = 47625,
    [switch]$KeepRunning
)

# Rebuilds the host-only bridge with the .NET Framework C# compiler. No .NET
# SDK is required. The bridge binary is checked in so normal plugin users do
# not need to compile anything.
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$sourceDir = Join-Path $root "bridge"
$binDir = Join-Path $root "bin"
$out = Join-Path $binDir "DshTiaBridge.exe"
$buildOut = Join-Path $binDir "DshTiaBridge.build.exe"
$csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"

if (-not (Test-Path -LiteralPath $csc)) { throw "C# compiler not found: $csc" }
if (-not (Test-Path -LiteralPath $ApiDir)) { throw "TIA Portal Public API directory not found: $ApiDir" }
$engineering = Join-Path $ApiDir "Siemens.Engineering.dll"
$hmi = Join-Path $ApiDir "Siemens.Engineering.Hmi.dll"
if (-not (Test-Path -LiteralPath $engineering)) { throw "Missing $engineering" }
if (-not (Test-Path -LiteralPath $hmi)) { throw "Missing $hmi" }

function Stop-Bridge {
    $cfgPath = Join-Path $env:LOCALAPPDATA "DshTiaAutomation\bridge.json"
    if (-not (Test-Path -LiteralPath $cfgPath)) { return }
    try {
        $cfg = Get-Content -LiteralPath $cfgPath -Raw | ConvertFrom-Json
        if ($cfg.port -ne $Port) { return }
        $headers = @{ "X-Dsh-Tia-Token" = $cfg.token }
        Invoke-RestMethod -Method Post -Uri "http://127.0.0.1:$Port/shutdown" -Headers $headers -TimeoutSec 8 | Out-Null
        for ($i = 0; $i -lt 30; $i++) {
            Start-Sleep -Milliseconds 300
            if (-not (Get-Process -Id $cfg.pid -ErrorAction SilentlyContinue)) { break }
        }
    } catch {
        Write-Warning "Could not stop an existing bridge: $($_.Exception.Message)"
    }
}

if (-not $KeepRunning) { Stop-Bridge }
if (Test-Path -LiteralPath $buildOut) { Remove-Item -LiteralPath $buildOut -Force }

$sources = @(Get-ChildItem -LiteralPath $sourceDir -Filter "*.cs" | Sort-Object Name | ForEach-Object FullName)
if ($sources.Count -eq 0) { throw "No bridge C# sources found in $sourceDir" }
$refs = @(
    $engineering,
    $hmi,
    "System.dll",
    "System.Core.dll",
    "System.Drawing.dll",
    "System.Web.dll",
    "System.Xml.dll",
    "System.Xml.Linq.dll",
    "System.Web.Extensions.dll"
)
$compilerArgs = @("/nologo", "/target:exe", "/optimize+", "/platform:anycpu", "/utf8output", "/out:$buildOut")
$compilerArgs += @($refs | ForEach-Object { if ($_ -match '^System') { "/r:$_" } else { "/r:$($_)" } })
$compilerArgs += $sources

& $csc @compilerArgs
if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $buildOut)) {
    throw "Bridge compilation failed with exit code $LASTEXITCODE"
}
if (-not $KeepRunning) {
    # Replacing only happens after a successful compilation.
    Copy-Item -LiteralPath $buildOut -Destination $out -Force
    Remove-Item -LiteralPath $buildOut -Force
}
$item = Get-Item -LiteralPath $(if ($KeepRunning) { $buildOut } else { $out })
Write-Host ("Built {0} ({1} bytes)" -f $item.FullName, $item.Length)
if (-not $KeepRunning) {
    Write-Host "Run scripts\ensure-bridge.ps1 from an elevated PowerShell to refresh the Openness whitelist and restart the S4U bridge task."
}
