# Builds Release and zips a package a player can run without building anything:
#   SE2Drivetrain.dll, 0Harmony.dll, launch.cmd (double-click), launch.ps1, find-game.ps1, README.pdf, LICENSE.txt, 0Harmony-LICENSE.txt, BlockShapes-LICENSE.txt, SE2Core-LICENSE.txt,
#   built-for.txt (the game build it was compiled against - the launcher won't pick an older one)
# Output: dist\SE2-Sherpa-Pathfinder-System_v<version>.zip
param([string]$Version = "0.1.0")
$ErrorActionPreference = "Stop"
$repo = $PSScriptRoot
$name = "SE2Drivetrain"

dotnet build $repo -c Release --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "Release build failed" }

$dist = Join-Path $repo "dist"
$stage = Join-Path $dist "stage"
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force $stage | Out-Null

Copy-Item (Join-Path $repo "bin\Release\$name.dll") $stage
Copy-Item (Join-Path $repo "bin\Release\0Harmony.dll") $stage
Copy-Item (Join-Path $repo "tools\launch.cmd") $stage
Copy-Item (Join-Path $repo "tools\launch.ps1") $stage
Copy-Item (Join-Path $repo "tools\find-game.ps1") $stage
# The README as a PDF with its pictures built in.
& (Join-Path $repo "tools\readme-pdf.ps1") -Out (Join-Path $stage "README.pdf")
# Sherpa's own licence (MIT).
Copy-Item (Join-Path $repo "LICENSE") (Join-Path $stage "LICENSE.txt")
# SE2Core comes from Keen's prototype-engineers skill, also MIT.
Copy-Item (Join-Path $repo "SE2Core\LICENSE.txt") (Join-Path $stage "SE2Core-LICENSE.txt")
# Harmony is MIT: its licence text must travel with 0Harmony.dll.
$harmonyLicense = Join-Path $repo "tools\0Harmony-LICENSE.txt"
if (-not (Test-Path $harmonyLicense)) { throw "tools\0Harmony-LICENSE.txt is missing; it must ship with 0Harmony.dll. Copy it from the skill's templates folder." }
Copy-Item $harmonyLicense $stage
# The block shape reader (Game\BlockPicture.cs) is based on MIT code: its licence text travels too.
$shapesLicense = Join-Path $repo "tools\BlockShapes-LICENSE.txt"
if (-not (Test-Path $shapesLicense)) { throw "tools\BlockShapes-LICENSE.txt is missing; it must ship with the plugin." }
Copy-Item $shapesLicense $stage

# The game build the DLL was compiled against (this machine's Game2Dir), for the launcher.
$props = Join-Path $repo "Game2Dir.local.props"
if (Test-Path $props) {
    $game2 = ([xml](Get-Content $props -Raw)).Project.PropertyGroup.Game2Dir
    $sim = Join-Path $game2 "Game2.Simulation.dll"
    if (Test-Path $sim) {
        Set-Content (Join-Path $stage "built-for.txt") (Get-Item $sim).VersionInfo.FileVersion -Encoding ascii
    }
}

$zip = Join-Path $dist "SE2-Sherpa-Pathfinder-System_v$Version.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
# Zip with forward-slash entry names: Compress-Archive in Windows PowerShell 5.1 writes
# backslashes, which non-Windows unzip tools treat as part of the file name.
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$stageFull = (Get-Item $stage).FullName
$archive = [IO.Compression.ZipFile]::Open($zip, 'Create')
try {
    foreach ($f in Get-ChildItem $stageFull -Recurse -File) {
        $entry = $f.FullName.Substring($stageFull.Length + 1).Replace('\', '/')
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $f.FullName, $entry) | Out-Null
    }
} finally { $archive.Dispose() }
Remove-Item $stage -Recurse -Force
Write-Host "Package created: $zip"
