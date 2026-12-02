# Dev: renders a gun wearing a camo through the projector (glass mode too) offline, headless, to PNGs (PaPGlassPreview).
#   .\glass_preview.ps1 -Build m4_build.json -Out storm.png -Camo gc_storm.png [-Extra @('-bolt','x.png',...)]
# The build comes from 99_Tools\eft_preset_build.py. Unity runs in batch mode: no window.
param(
    [Parameter(Mandatory)] [string]$Build,
    [Parameter(Mandatory)] [string]$Out,
    [Parameter(Mandatory)] [string]$Camo,
    [string[]]$Extra = @()
)
$ErrorActionPreference = 'Stop'
$unity = 'E:\Unity\2022.3.43f1\Editor\Unity.exe'
$here = $PSScriptRoot
$project = Join-Path $here 'UnityProject'
Copy-Item (Join-Path $here 'UnityAssets\PaP\Camo\pap_projected_camo.shader') (Join-Path $project 'Assets\PaP\Camo') -Force
Copy-Item (Join-Path $here 'UnityAssets\PaP\Editor\PaPGlassPreview.cs') (Join-Path $project 'Assets\PaP\Editor') -Force
$log = Join-Path $here 'logs\glass_preview.log'
$a = @('-batchmode', '-projectPath', "`"$project`"", '-executeMethod', 'PaP.Editor.PaPGlassPreview.Run',
    '-previewBuild', "`"$Build`"", '-previewOut', "`"$Out`"", '-camo', "`"$Camo`"", '-logFile', "`"$log`"") + $Extra
$p = Start-Process -FilePath $unity -ArgumentList $a -Wait -PassThru -NoNewWindow
Select-String -Path $log -Pattern '\[PaPGlass\]|error CS|Shader error' | ForEach-Object { $_.Line }
if ($p.ExitCode -ne 0) { throw "Unity exited with $($p.ExitCode): $log" }
