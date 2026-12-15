$ErrorActionPreference = 'Stop'

$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$raftDir = 'd:\Program Files (x86)\Steam\steamapps\common\Raft'
$managed = Join-Path $raftDir 'Raft_Data\Managed'
$bepCore = Join-Path $raftDir 'BepInEx\core'
$srcDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$stageDll = Join-Path $srcDir 'RaftAAALighting.dll'
$outDll = Join-Path $raftDir 'BepInEx\plugins\RaftAAALighting.dll'

$refs = @(
    (Join-Path $managed 'mscorlib.dll'),
    (Join-Path $managed 'netstandard.dll'),
    (Join-Path $managed 'System.dll'),
    (Join-Path $managed 'System.Core.dll'),
    (Join-Path $managed 'UnityEngine.dll'),
    (Join-Path $managed 'UnityEngine.CoreModule.dll'),
    (Join-Path $managed 'UnityEngine.AssetBundleModule.dll'),
    (Join-Path $managed 'UnityEngine.AnimationModule.dll'),
    (Join-Path $managed 'UnityEngine.PhysicsModule.dll'),
    (Join-Path $managed 'UnityEngine.TerrainModule.dll'),
    (Join-Path $managed 'UnityEngine.ParticleSystemModule.dll'),
    (Join-Path $managed 'UnityEngine.IMGUIModule.dll'),
    (Join-Path $managed 'UnityEngine.InputLegacyModule.dll'),
    (Join-Path $managed 'UnityEngine.TextRenderingModule.dll'),
    (Join-Path $managed 'UnityEngine.UI.dll'),
    (Join-Path $managed 'Assembly-CSharp.dll'),
    (Join-Path $bepCore 'BepInEx.dll'),
    (Join-Path $bepCore '0Harmony.dll')
)

$argsList = @(
    '/nologo',
    '/target:library',
    '/optimize+',
    '/noconfig',
    '/nostdlib',
    '/codepage:65001',
    '/utf8output',
    "/out:$stageDll"
)

foreach ($r in $refs) {
    if (Test-Path $r) {
        $argsList += "/reference:$r"
    }
}

$bundlePath = Join-Path $srcDir 'raftaaa_cachedshadows.bundle'
if (Test-Path $bundlePath) {
    $argsList += "/resource:$bundlePath,raftaaa_cachedshadows.bundle"
}

$codeDir = Join-Path $srcDir 'src'
$sources = Get-ChildItem -LiteralPath $codeDir -Recurse -File -Filter '*.cs' | Sort-Object FullName | ForEach-Object { $_.FullName }
$argsList += $sources

Write-Output "Compiling RaftAAALighting.dll with csc.exe..."
& $csc @argsList
if ($LASTEXITCODE -ne 0) {
    throw "csc.exe failed with exit code $LASTEXITCODE"
}

Write-Output "SUCCESS: Compiled $stageDll"
try {
    Copy-Item -LiteralPath $stageDll -Destination $outDll -Force
    Write-Output "DEPLOYED: $outDll"
    Get-Item $outDll | Select-Object FullName, Length, LastWriteTime
} catch {
    Write-Output "LOCKED: Raft.exe is currently running, so $outDll could not be overwritten yet."
    Write-Output "Close Raft and re-run build.ps1 (or copy $stageDll to $outDll)."
}
