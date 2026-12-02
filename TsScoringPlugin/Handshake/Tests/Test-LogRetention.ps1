# Log folder + retention (Owner decision 2026-12-02), offline: <user profile>\Downloads\TScoring-Logs, the clean-end marks of the three writers and the Caller's cleanup
# of the clean logs of finished BVE processes. Compiles Shared\ObservationLog.cs (/define:CALLER_DLL) + Shared\HandshakeProtocol.cs + the Current telemetry log
# (TsScoringPlugin\CurrentDataPlane.cs with Telemetry\Shared\DataPlaneProtocol.cs + TelemetryDirectoryReader.cs) + the FileTelemetryDiag class cut out of
# Telemetry\Legacy\src\LegacyTelemetryExtension.cs with the harness (Roslyn csc, LangVersion 9) into a temp folder and runs it against private temp folders.
# No BVE, no Downloads write, no network, no window. The live process of the PID checks is this PowerShell process. ASCII-only on purpose.
# -Samples <folder>: also prints how the judgement classifies the real logs of that folder (read only, information only).
param([string]$Root = (Split-Path $PSScriptRoot -Parent), [string]$Samples = '')
Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'
$script:pass = 0; $script:fail = 0
function Check([string]$name, [bool]$ok) { if ($ok) { $script:pass++; Write-Host ('PASS ' + $name) } else { $script:fail++; Write-Host ('FAIL ' + $name) } }

$csc = @('C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\Roslyn\csc.exe', 'C:\Program Files (x86)\Microsoft Visual Studio\18\BuildTools\MSBuild\Current\Bin\Roslyn\csc.exe') | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $csc) { throw 'Roslyn csc.exe not found' }
$plugin = Split-Path $Root -Parent
$work = Join-Path ([IO.Path]::GetTempPath()) ('logretention-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force $work | Out-Null
try {
    # the Legacy file log class, cut out of the host adapter (the rest of that file needs the AtsEX host)
    $legacy = [IO.File]::ReadAllText((Join-Path $Root 'Telemetry\Legacy\src\LegacyTelemetryExtension.cs'), (New-Object Text.UTF8Encoding($false)))
    $from = $legacy.IndexOf('    internal sealed class FileTelemetryDiag : ITelemetryDiag')
    $to = $legacy.LastIndexOf('}')
    Check 'S00 the FileTelemetryDiag class is found in LegacyTelemetryExtension.cs' ($from -gt 0)
    $cut = Join-Path $work 'FileTelemetryDiag.cs'
    $text = "using System;`r`nusing System.Collections.Generic;`r`nnamespace TSScoringPlugin.Telemetry`r`n{`r`n    internal interface ITelemetryDiag { void Event(string name, string detail); }`r`n" + $legacy.Substring($from, $to - $from) + "}`r`n"
    [IO.File]::WriteAllText($cut, $text, (New-Object Text.UTF8Encoding($false)))

    $exe = Join-Path $work 'harness.exe'
    $sources = @(
        (Join-Path $Root 'Shared\ObservationLog.cs'), (Join-Path $Root 'Shared\HandshakeProtocol.cs'),
        (Join-Path $Root 'Telemetry\Shared\DataPlaneProtocol.cs'), (Join-Path $Root 'Telemetry\Shared\TelemetryDirectoryReader.cs'), (Join-Path $plugin 'TsScoringPlugin\CurrentDataPlane.cs'),
        $cut, (Join-Path $Root 'Tests\LogRetention\Harness.cs'))
    $out = & $csc /nologo /target:exe /langversion:9 /nullable:disable /define:CALLER_DLL /out:$exe @sources 2>&1
    Check 'S01 the harness compiles' (($LASTEXITCODE -eq 0) -and (Test-Path $exe))
    if ($LASTEXITCODE -ne 0) { $out | ForEach-Object { Write-Host $_ } }
    $harnessArgs = @((Join-Path $work 'logs'), $PID)
    if ($Samples -ne '') { $harnessArgs += @('--samples', $Samples) }
    $run = @()
    if (Test-Path $exe) { $run = & $exe @harnessArgs 2>&1 }
    $run | ForEach-Object { Write-Host $_ }
    Check 'S02 every runtime check of the harness passed (R1..R5)' (($LASTEXITCODE -eq 0) -and (@($run | Where-Object { $_ -like 'FAIL *' }).Count -eq 0) -and (@($run | Where-Object { $_ -like 'PASS *' }).Count -gt 50))

    # static: where the marks and the cleanup are called
    $session = [IO.File]::ReadAllText((Join-Path $Root 'Caller\src\HandshakeSession.cs'))
    Check 'S03 the cleanup runs on the Caller monitor thread right after MONITOR_LOOP_BEGIN (never the UI thread)' ($session -match 'Obs\("MONITOR_LOOP_BEGIN"[^\r\n]*\r?\n\s*ObservationLog\.CleanUpFinishedRuns\(\);')
    $inputDevice = [IO.File]::ReadAllText((Join-Path $Root 'Caller\src\TsScoringCallerInputDevice.cs'))
    Check 'S04 the Caller writes its RUN_END right after F11_A2_INPUT_DISPOSE_END' ($inputDevice -match 'F11_A2_INPUT_DISPOSE_END[^\r\n]*\r?\n\s*ObservationLog\.WriteRunEnd\(')
    foreach ($bridge in @('Bridge\src\TsScoringBridgePrototype.cs', 'Bridge\Legacy\src\TsScoringLegacyBridge.cs')) {
        $b = [IO.File]::ReadAllText((Join-Path $Root $bridge))
        Check ('S05 ' + $bridge + ' writes its RUN_END right after BRIDGE_DISPOSE_END') ($b -match 'BRIDGE_DISPOSE_END[^\r\n]*\r?\n\s*ObservationLog\.WriteRunEnd\(')
    }
    $class1 = [IO.File]::ReadAllText((Join-Path $plugin 'TsScoringPlugin\Class1.cs'))
    Check 'S06 the Current telemetry plugin writes its run-end in Dispose' ($class1 -match 'diagnostics\.WriteRunEnd\(\)')
    Check 'S07 the Legacy telemetry extension writes its TEL_RUN_END right after TEL_FINAL' ($legacy -match 'TEL_FINAL[^\r\n]*\r?\n\s*diag\.RunEnd\(\);')
    $obs = [IO.File]::ReadAllText((Join-Path $Root 'Shared\ObservationLog.cs'))
    Check 'S08 the cleanup is Caller-only (#if CALLER_DLL) and checks liveness with Process.GetProcessById' (($obs -match '#if CALLER_DLL[\s\S]*CleanUpFinishedRuns[\s\S]*Process\.GetProcessById[\s\S]*#endif'))
}
finally {
    Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
}
Write-Host ''
Write-Host ('PASS=' + $script:pass + ' FAIL=' + $script:fail)
if ($script:fail -ne 0) { exit 1 }
Write-Host 'Log folder + retention tests passed.'
