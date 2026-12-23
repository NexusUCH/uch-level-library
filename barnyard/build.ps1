# Builds build\Level Library\LevelLibrary.dll (the Barnyard version) with the .NET Framework compiler
# that ships with Windows. Nothing is copied into the game.
# Usage: .\build.ps1                                          (finds the game through Steam)
#        .\build.ps1 -GamePath "D:\Games\Ultimate Chicken Horse"
#        .\build.ps1 -CompUchPath "D:\Downloads\CompUCH.dll"    (when Barnyard is not installed in that game folder)
param(
    [string]$GamePath,
    [string]$CompUchPath
)
$ErrorActionPreference = 'Stop'

function Find-Game {
    $steam = (Get-ItemProperty 'HKCU:\Software\Valve\Steam' -ErrorAction SilentlyContinue).SteamPath
    if (-not $steam) { return $null }
    $libraries = @($steam)
    $list = Join-Path $steam 'steamapps\libraryfolders.vdf'
    if (Test-Path -LiteralPath $list) {
        foreach ($match in [regex]::Matches([IO.File]::ReadAllText($list), '"path"\s+"([^"]+)"')) { $libraries += $match.Groups[1].Value.Replace('\\', '\') }
    }
    foreach ($library in $libraries) {
        $game = [IO.Path]::Combine($library, 'steamapps\common\Ultimate Chicken Horse')
        if (Test-Path -LiteralPath $game) { return $game }
    }
    return $null
}

if (-not $GamePath) { $GamePath = Find-Game }
if (-not $GamePath) { throw 'Ultimate Chicken Horse not found. Pass -GamePath.' }
$managed = [IO.Path]::Combine($GamePath, 'UltimateChickenHorse_Data\Managed')
$core = [IO.Path]::Combine($GamePath, 'BepInEx\core')
if (-not $CompUchPath) { $CompUchPath = [IO.Path]::Combine($GamePath, 'BepInEx\plugins\CompUCH\CompUCH.dll') }
if (-not (Test-Path -LiteralPath ([IO.Path]::Combine($managed, 'Assembly-CSharp.dll')))) { throw "Game not found at '$GamePath'. Pass -GamePath." }
if (-not (Test-Path -LiteralPath ([IO.Path]::Combine($core, 'BepInEx.dll')))) { throw "BepInEx not found in '$GamePath'. Install the Barnyard client first." }
if (-not (Test-Path -LiteralPath $CompUchPath)) { throw "CompUCH.dll not found at '$CompUchPath'. Install the Barnyard client or pass -CompUchPath." }
$CompUchPath = (Resolve-Path -LiteralPath $CompUchPath).ProviderPath

$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$package = Join-Path $PSScriptRoot 'build\Level Library'
New-Item -ItemType Directory -Force $package | Out-Null
$output = Join-Path $package 'LevelLibrary.dll'
$options = @('/nologo', '/langversion:5', '/nostdlib+', '/target:library', '/optimize+', '/debug-', '/warn:4', '/warnaserror+', "/out:`"$output`"")
foreach ($reference in Get-ChildItem -LiteralPath $managed -Filter '*.dll') { $options += "/reference:`"$($reference.FullName)`"" }
foreach ($name in 'BepInEx.dll', '0Harmony.dll') { $options += "/reference:`"$([IO.Path]::Combine($core, $name))`"" }
$options += "/reference:`"$CompUchPath`""
foreach ($source in Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'Source') -Filter '*.cs') { $options += "`"$($source.FullName)`"" }
# A response file keeps the command line short, wherever the game is installed.
$response = Join-Path $PSScriptRoot 'build\csc.rsp'
[IO.File]::WriteAllLines($response, [string[]]$options, (New-Object Text.UTF8Encoding $true))
$result = & $compiler /noconfig "@$response"
$code = $LASTEXITCODE
Remove-Item -LiteralPath $response
if ($code -ne 0) { throw ($result -join [Environment]::NewLine) }
Write-Output "Built $output"
