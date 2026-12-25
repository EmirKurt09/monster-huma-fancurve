<#
.SYNOPSIS
    Installs the FanCurve service for the Monster Huma H5 V4.2 (ITE IT5570 embedded controller).

.DESCRIPTION
    Run from an elevated (Administrator) PowerShell. The script
      1. installs the signed PawnIO driver with winget if it is missing,
      2. downloads the official PawnIO modules release and verifies its SHA-256,
      3. compiles the service with the C# compiler that ships with Windows,
      4. installs it to "C:\Program Files\FanCurve" and registers a start-up task that runs as SYSTEM.

.PARAMETER ProbeOnly
    Only read and print what the controller reports. Nothing is written to the controller and the
    service is not installed. Use this first on any machine other than the Huma H5 V4.2.

.PARAMETER Force
    Skip the laptop model check. On another model this is at your own risk: the fan may sit on a
    different PWM channel there.
#>
[CmdletBinding()]
param(
    [switch]$ProbeOnly,
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path

$ModulesUrl = 'https://github.com/namazso/PawnIO.Modules/releases/download/0.2.12/release_0_2_12.zip'
$ModulesSha256 = '09698897ce19b92f1043a2e322cfcf0b1fe823e0b576971b178a65244fb0af9d'
$SupportedModel = 'HUMA H5 V4.2'

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
if (-not ([Security.Principal.WindowsPrincipal]$identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this script from an elevated (Administrator) PowerShell.'
}

$model = (Get-CimInstance Win32_ComputerSystem).Model
Write-Host "Laptop model: $model"
if ($model -ne $SupportedModel -and -not $Force -and -not $ProbeOnly) {
    throw "This was written for the '$SupportedModel'. Run '.\install.ps1 -ProbeOnly' first; use -Force only if the values make sense."
}

# --- 1. PawnIO driver -------------------------------------------------------------------------
$pawnDll = Join-Path $env:ProgramFiles 'PawnIO\PawnIOLib.dll'
if (-not (Test-Path $pawnDll)) {
    Write-Host 'Installing the PawnIO driver with winget...'
    winget install --id namazso.PawnIO -e --silent --accept-package-agreements --accept-source-agreements --disable-interactivity
    if (-not (Test-Path $pawnDll)) {
        throw 'PawnIO was not installed. Install it from https://pawnio.eu and run this script again.'
    }
}

# --- 2. PawnIO modules (LpcIO, IntelMSR) ------------------------------------------------------
$work = Join-Path $here 'build'
New-Item -ItemType Directory -Force $work | Out-Null
$zip = Join-Path $work 'pawnio-modules.zip'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
Write-Host 'Downloading PawnIO modules...'
Invoke-WebRequest $ModulesUrl -OutFile $zip -UseBasicParsing
if ((Get-FileHash $zip -Algorithm SHA256).Hash -ne $ModulesSha256) {
    Remove-Item $zip -Force
    throw 'The downloaded PawnIO modules archive does not match the expected SHA-256.'
}
$modules = Join-Path $work 'modules'
Expand-Archive $zip -DestinationPath $modules -Force
foreach ($name in 'LpcIO.bin', 'IntelMSR.bin') {
    $found = Get-ChildItem $modules -Recurse -Filter $name | Select-Object -First 1
    if (-not $found) { throw "$name is missing from the PawnIO modules archive." }
    Copy-Item $found.FullName (Join-Path $work $name) -Force
}

# --- Probe: read-only look at the controller --------------------------------------------------
if ($ProbeOnly) {
    Add-Type -Path (Join-Path $here 'src\PawnIo.cs')
    [PawnModule]::Init($pawnDll)
    foreach ($slot in 0, 1) {
        $sio = New-Object I2ec (Join-Path $work 'LpcIO.bin'), $slot
        $id = ($sio.SioIn(0x20) -shl 8) -bor $sio.SioIn(0x21)
        $port = if ($slot -eq 0) { '0x2E' } else { '0x4E' }
        Write-Host ('Controller on port {0}: chip id 0x{1:X4}' -f $port, $id)
        if ($id -eq 0x5570) {
            $rpm = ($sio.Read(0x0476) -shl 8) -bor $sio.Read(0x0477)
            Write-Host ('  PWM channel 7 duty (0x1809)        : {0} / 255' -f $sio.Read(0x1809))
            Write-Host ('  firmware fan speed (0x0476)        : {0} rpm' -f $rpm)
            Write-Host ('  firmware CPU temperature (0x0F41)  : {0} C' -f $sio.Read(0x0F41))
            Write-Host ('  firmware duty mirror (0x044B)      : {0}' -f $sio.Read(0x044B))
        }
        $sio.Dispose()
    }
    $msr = New-Object Msr (Join-Path $work 'IntelMSR.bin')
    $tj = $msr.TjMax()
    Write-Host ('CPU package temperature (MSR): {0} C (TjMax {1})' -f $msr.PackageTemp($tj), $tj)
    $msr.Dispose()
    Write-Host ''
    Write-Host 'On a compatible machine: chip id is 0x5570, the duty and its mirror match, the fan speed is'
    Write-Host 'plausible for what you hear, and the two temperatures are within a few degrees of each other.'
    return
}

# --- 3. Build ----------------------------------------------------------------------------------
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw "C# compiler not found at $csc (.NET Framework 4.x is required)." }
$exe = Join-Path $work 'FanCurve.exe'
& $csc /nologo /codepage:65001 /target:winexe /platform:x64 /optimize+ /r:System.ServiceProcess.dll "/out:$exe" (Join-Path $here 'src\FanCurve.cs') (Join-Path $here 'src\PawnIo.cs')
if ($LASTEXITCODE -ne 0) { throw 'Compiling the service failed.' }

# --- 4. Install --------------------------------------------------------------------------------
$inst = Join-Path $env:ProgramFiles 'FanCurve'
$data = Join-Path $env:ProgramData 'FanCurve'

Stop-ScheduledTask -TaskName 'FanCurve' -ErrorAction SilentlyContinue
Get-Process FanCurve -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500

New-Item -ItemType Directory -Force $inst | Out-Null
Get-ChildItem $inst | Remove-Item -Recurse -Force
Copy-Item $exe, (Join-Path $work 'LpcIO.bin'), (Join-Path $work 'IntelMSR.bin'), (Join-Path $here 'uninstall.ps1') $inst -Force

# Data folder: only SYSTEM and administrators may create files in it; everyone may read.
New-Item -ItemType Directory -Force $data | Out-Null
icacls $data /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-32-545:(OI)(CI)RX' | Out-Null

$action = New-ScheduledTaskAction -Execute (Join-Path $inst 'FanCurve.exe')
$trigger = New-ScheduledTaskTrigger -AtStartup
$principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 10 -RestartInterval (New-TimeSpan -Minutes 1)
Register-ScheduledTask -TaskName 'FanCurve' -Description 'Custom fan curve for the ITE IT5570 embedded controller. Settings: C:\ProgramData\FanCurve\fancurve.cfg' -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null
Start-ScheduledTask -TaskName 'FanCurve'

# The service writes the default settings file on first start; let signed-in users edit that one file.
$cfg = Join-Path $data 'fancurve.cfg'
for ($i = 0; $i -lt 40 -and -not (Test-Path $cfg); $i++) { Start-Sleep -Milliseconds 250 }
if (Test-Path $cfg) { icacls $cfg /grant '*S-1-5-32-545:M' | Out-Null }

Start-Sleep -Seconds 4
Write-Host ''
Write-Host "Installed. Task state: $((Get-ScheduledTask -TaskName 'FanCurve').State)"
Write-Host "Settings : $cfg"
Write-Host "Status   : $(Join-Path $data 'status.txt')"
Write-Host "Log      : $(Join-Path $data 'fancurve.log')"
Get-Content (Join-Path $data 'status.txt') -ErrorAction SilentlyContinue
