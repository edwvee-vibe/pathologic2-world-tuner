# Build the mod's shaders with the Unity version of the game (2022.3.62f3) into res\worldtuner-shaders,
# which build.ps1 embeds into the plugin DLL. Needed only after changing unity\Assets\WorldTuner\*.shader.
# Example: powershell -NoProfile -ExecutionPolicy Bypass -File build-shaders.ps1 [-Unity "C:\Program Files\Unity 2022.3.62f3\Editor\Unity.exe"]
param(
    [string]$Unity = "C:\Program Files\Unity 2022.3.62f3\Editor\Unity.exe"
)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
if (-not (Test-Path $Unity)) { throw "Unity not found: $Unity" }
$log = Join-Path $root 'unity\build-shaders.log'
$p = Start-Process -FilePath $Unity -Wait -PassThru -NoNewWindow -ArgumentList @(
    '-batchmode', '-quit', '-nographics',
    '-projectPath', "`"$root\unity`"",
    '-executeMethod', 'BuildShaders.Build',
    '-logFile', "`"$log`"")
if ($p.ExitCode -ne 0) {
    Get-Content $log -Tail 40
    throw "Unity failed (exit code $($p.ExitCode)), log: $log"
}
Select-String -Path $log -Pattern 'error|WorldTuner shaders' | Select-Object -First 20 | ForEach-Object { $_.Line }
Get-Item "$root\res\worldtuner-shaders" | Select-Object Name, Length
