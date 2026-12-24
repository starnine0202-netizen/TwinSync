# Publish a self-contained Windows x64 build.
# .NET 8 runtime is bundled; the target PC does not need .NET installed.
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'TwinSync.csproj'
$out = Join-Path $PSScriptRoot 'publish\win-x64'
dotnet --info
if ($LASTEXITCODE -ne 0) { throw '.NET SDK 8 is required to publish TwinSync.' }
dotnet restore $project -r win-x64
if ($LASTEXITCODE -ne 0) { throw 'Restore failed.' }
dotnet publish $project -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o $out
if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }
Write-Host ''
Write-Host 'TwinSync is ready:'
Write-Host (Join-Path $out 'TwinSync.exe')
