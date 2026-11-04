param(
    [string]$GameDirectory = 'C:\Program Files (x86)\Steam\steamapps\common\Ultimate Chicken Horse'
)
# Builds build\Level Library\ (DLL + manifest + icon) against your own UCH install. No game files are stored in this repo.
$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $compiler)) { $compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe' }
if (-not (Test-Path -LiteralPath $compiler)) { throw 'Windows .NET Framework C# compiler not found.' }
$managed = Join-Path $GameDirectory 'UltimateChickenHorse_Data\Managed'
$outDir = Join-Path $PSScriptRoot 'build\Level Library'
New-Item -ItemType Directory -Force $outDir | Out-Null
$output = Join-Path $outDir 'LevelLibrary.dll'
$refs = @((Join-Path $GameDirectory 'BepInEx\core\BepInEx.dll'), (Join-Path $GameDirectory 'BepInEx\core\0Harmony.dll'))
foreach ($name in @('Assembly-CSharp.dll', 'AK.Wwise.Unity.API.WwiseTypes.dll', 'AK.Wwise.Unity.API.dll', 'GameSparks.dll', 'GameSparks.Api.dll', 'UnityEngine.dll', 'UnityEngine.CoreModule.dll', 'UnityEngine.UI.dll',
    'UnityEngine.UIModule.dll', 'UnityEngine.TextRenderingModule.dll', 'UnityEngine.InputLegacyModule.dll',
    'UnityEngine.Physics2DModule.dll', 'UnityEngine.UnityWebRequestModule.dll', 'UnityEngine.UNETModule.dll',
    'com.unity.multiplayer-hlapi.Runtime.dll', 'netstandard.dll')) { $refs += Join-Path $managed $name }
$arguments = @('/nologo', '/target:library', '/optimize+', '/platform:anycpu', '/warn:4', ('/out:' + $output))
foreach ($reference in $refs) {
    if (-not (Test-Path -LiteralPath $reference)) { throw "Missing assembly: $reference" }
    $arguments += '/reference:' + $reference
}
$arguments += @(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'Source') -Filter '*.cs' | ForEach-Object { $_.FullName })
& $compiler @arguments
if ($LASTEXITCODE -ne 0) { throw 'Level Library build failed.' }
Copy-Item (Join-Path $PSScriptRoot 'package\Level Library\*') $outDir -Force
Get-FileHash -LiteralPath $output -Algorithm SHA256 | Format-List
