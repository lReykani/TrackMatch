$ErrorActionPreference = 'Stop'
$output = Join-Path $PSScriptRoot 'dist'
$stage = Join-Path $PSScriptRoot 'obj\community'
dotnet publish (Join-Path $PSScriptRoot 'TrackMatch.csproj') -c Release -r win-x64 `
    --self-contained true -o $stage -p:PublishSingleFile=true `
    -p:RuntimeFrameworkVersion=10.0.16 -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false
if ($LASTEXITCODE) { throw 'Publishing TrackMatch Community failed.' }
$licenses = Join-Path $output 'licenses'
New-Item -ItemType Directory -Path $licenses -Force | Out-Null
Copy-Item -LiteralPath "$stage\TrackMatch.exe" -Destination $output -Force
Copy-Item -LiteralPath "$PSScriptRoot\README.txt" -Destination $output -Force
Copy-Item -Path "$PSScriptRoot\licenses\*.txt" -Destination $licenses -Force
Copy-Item -LiteralPath "$PSScriptRoot\ui\OFL.txt" -Destination $licenses -Force
Write-Host "Ready: $output\TrackMatch.exe"
