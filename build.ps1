$ErrorActionPreference = "Stop"
dotnet restore
dotnet build -c Release
Write-Host ""
Write-Host "Build output: .\bin\Release\net8.0-windows\TwinSync.exe"