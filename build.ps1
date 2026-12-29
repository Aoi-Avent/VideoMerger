# VideoMerger local build (Windows, PowerShell)
#
# Publishes the GUI and CLI as single-file, self-contained win-x64
# executables into .\publish\ :
#   publish\VideoMerger.exe
#   publish\VideoMerger.Cli.exe
#
# Requires the .NET 8 SDK. Usage (from the repository root):
#   .\build.ps1
#
# The installer is not built here; see installer\VideoMerger.iss
# (it is compiled in GitHub Actions, or locally with Inno Setup 6:
#   ISCC.exe /DMyAppVersion=<version> installer\VideoMerger.iss )

$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

$version = (Get-Content -LiteralPath (Join-Path $PSScriptRoot 'VERSION') -Raw).Trim()
if (-not $version) { throw 'VERSION file is empty.' }

Write-Host "VideoMerger $version - publishing GUI and CLI (win-x64, single-file, self-contained)..."
Write-Host ''

$publishArgs = @(
    '-c', 'Release',
    '-r', 'win-x64',
    '--self-contained', 'true',
    '-p:PublishSingleFile=true',
    '-p:IncludeNativeLibrariesForSelfExtract=true',
    '-p:EnableWindowsTargeting=true',
    "-p:Version=$version",
    '-o', 'publish'
)

Write-Host '==> GUI: VideoMerger\VideoMerger.csproj'
& dotnet publish 'VideoMerger\VideoMerger.csproj' @publishArgs
if ($LASTEXITCODE -ne 0) { throw "GUI publish failed with exit code $LASTEXITCODE" }

Write-Host ''
Write-Host '==> CLI: VideoMerger.Cli\VideoMerger.Cli.csproj'
& dotnet publish 'VideoMerger.Cli\VideoMerger.Cli.csproj' @publishArgs
if ($LASTEXITCODE -ne 0) { throw "CLI publish failed with exit code $LASTEXITCODE" }

foreach ($exe in @('publish\VideoMerger.exe', 'publish\VideoMerger.Cli.exe')) {
    if (-not (Test-Path -LiteralPath $exe)) {
        throw "Expected publish output is missing: $exe"
    }
}

Write-Host ''
Write-Host 'Done. Output:'
Write-Host '  publish\VideoMerger.exe'
Write-Host '  publish\VideoMerger.Cli.exe'
Write-Host ''
Write-Host 'Note: ffmpeg / ffprobe are not bundled; they must be on PATH'
Write-Host '      (winget install Gyan.FFmpeg).'
