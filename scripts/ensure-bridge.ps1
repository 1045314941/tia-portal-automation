param(
    [int]$Port = 47625,
    [string]$DataDir = "",
    [switch]$NoStart
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $root "bin\DshTiaBridge.exe"
$taskName = "DshTiaAutomationBridge"

if (-not (Test-Path -LiteralPath $exe)) {
    throw "Bridge executable was not found: $exe"
}
if ([string]::IsNullOrWhiteSpace($DataDir)) {
    if ([string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) {
        throw "LOCALAPPDATA is not available; pass -DataDir explicitly."
    }
    $DataDir = Join-Path $env:LOCALAPPDATA "DshTiaAutomation"
}

# Task Scheduler can launch an S4U action only from an ASCII path. A workspace
# such as D:\DSH工作区 makes Start-ScheduledTask return 0x80070001 even though
# the executable and its whitelist are valid. Keep the built exe in the repo,
# but copy it to the ASCII data directory before registering the task.
$sourceExe = $exe
$runtimeDir = Join-Path $DataDir "bin"
$runtimeExe = Join-Path $runtimeDir "DshTiaBridge.exe"
New-Item -ItemType Directory -Path $runtimeDir -Force | Out-Null
$sourceHash = (Get-FileHash -LiteralPath $sourceExe -Algorithm SHA256).Hash
$runtimeHash = if (Test-Path -LiteralPath $runtimeExe) { (Get-FileHash -LiteralPath $runtimeExe -Algorithm SHA256).Hash } else { "" }
if ($sourceHash -ne $runtimeHash) {
    Copy-Item -LiteralPath $sourceExe -Destination $runtimeExe -Force
}
$exe = $runtimeExe

# The bridge is deliberately hosted outside the DSH process. The TIA Openness
# client must run under a token that belongs to the local "Siemens TIA Openness"
# group. A scheduled task with an S4U token and Highest run level receives that
# group on this machine, even when the calling shell is already elevated.
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Administrator rights are required once to register the bridge task and update the TIA Portal Openness whitelist. Run this script from an elevated PowerShell."
}

function Get-Health {
    try {
        return Invoke-RestMethod -Uri "http://127.0.0.1:$Port/health" -TimeoutSec 2
    } catch {
        return $null
    }
}

if (-not $NoStart) {
    $existing = Get-Health
    if ($null -ne $existing -and $existing.ok) {
        [pscustomobject]@{ ok = $true; alreadyRunning = $true; port = $Port; pid = $existing.pid; task = $taskName; exe = $exe } | ConvertTo-Json -Compress
        exit 0
    }
}

$whitelistRoot = "HKLM:\SOFTWARE\Siemens\Automation\Openness\20.0\Whitelist"
$appKey = Join-Path $whitelistRoot ([IO.Path]::GetFileName($exe))
$entryKey = Join-Path $appKey "Entry"
New-Item -Path $entryKey -Force | Out-Null

$sha = [Security.Cryptography.SHA256]::Create()
try {
    $hash = [Convert]::ToBase64String($sha.ComputeHash([IO.File]::ReadAllBytes($exe)))
} finally {
    $sha.Dispose()
}
$modified = (Get-Item -LiteralPath $exe).LastWriteTimeUtc.ToString("yyyy/MM/dd HH:mm:ss.fff", [CultureInfo]::InvariantCulture)
New-ItemProperty -LiteralPath $entryKey -Name "Path" -Value $exe -PropertyType String -Force | Out-Null
New-ItemProperty -LiteralPath $entryKey -Name "DateModified" -Value $modified -PropertyType String -Force | Out-Null
New-ItemProperty -LiteralPath $entryKey -Name "FileHash" -Value $hash -PropertyType String -Force | Out-Null

if ($NoStart) {
    [pscustomobject]@{ ok = $true; whitelisted = $true; exe = $exe; dateModified = $modified; hash = $hash } | ConvertTo-Json -Compress
    exit 0
}

$previous = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
if ($null -ne $previous) {
    if ($previous.State -eq "Running") {
        Stop-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 600
    }
    $previous | Unregister-ScheduledTask -Confirm:$false
}

$user = "$env:USERDOMAIN\$env:USERNAME"
$quotable = '"' + ($DataDir -replace '"', '\"') + '"'
$action = New-ScheduledTaskAction -Execute $exe -Argument "serve --port $Port --data $quotable" -WorkingDirectory (Split-Path -Parent $exe)
$taskPrincipal = New-ScheduledTaskPrincipal -UserId $user -LogonType S4U -RunLevel Highest
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew -StartWhenAvailable -Hidden
$task = Register-ScheduledTask -TaskName $taskName -Action $action -Principal $taskPrincipal -Settings $settings -Description "DSH TIA Portal automation bridge (local only)" -Force
Start-ScheduledTask -TaskName $taskName

$health = $null
for ($i = 0; $i -lt 60; $i++) {
    Start-Sleep -Milliseconds 300
    $health = Get-Health
    if ($null -ne $health -and $health.ok) { break }
}
if ($null -eq $health -or -not $health.ok) {
    throw "The bridge task was registered, but its local health endpoint did not come up within 18 seconds. See $DataDir\logs\bridge.log and Get-ScheduledTaskInfo -TaskName $taskName."
}

[pscustomobject]@{ ok = $true; alreadyRunning = $false; port = $Port; pid = $health.pid; task = $taskName; exe = $exe; dataDir = $DataDir } | ConvertTo-Json -Compress
