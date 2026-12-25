<#
.SYNOPSIS
    Removes the FanCurve service. Run from an elevated (Administrator) PowerShell.

.DESCRIPTION
    Once the service stops, the controller firmware walks the fan back to its stock behaviour by
    itself within a few seconds. The PawnIO driver is left installed.
#>
$ErrorActionPreference = 'Continue'

Stop-ScheduledTask -TaskName 'FanCurve' -ErrorAction SilentlyContinue
Unregister-ScheduledTask -TaskName 'FanCurve' -Confirm:$false -ErrorAction SilentlyContinue
Get-Process FanCurve -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Seconds 1

Remove-Item (Join-Path $env:ProgramData 'FanCurve') -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item (Join-Path $env:ProgramFiles 'FanCurve') -Recurse -Force -ErrorAction SilentlyContinue

Write-Host 'FanCurve removed; the fan is back under firmware control.'
Write-Host 'To remove the PawnIO driver as well: winget uninstall namazso.PawnIO'
