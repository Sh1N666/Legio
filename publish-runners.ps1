$ErrorActionPreference = "Stop"
$RootDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$OutDir = Join-Path $RootDir "publish"

Write-Host "=== Building standalone self-contained executables for Windows (win-x64) & Linux (linux-x64) ==="

dotnet publish "$RootDir/Legio.Runner/Legio.Runner.csproj" `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:EnableCompressionInSingleFile=true `
    -p:PublishDocumentationFile=false `
    -p:DebugType=none `
    -o "$OutDir/win-x64"

dotnet publish "$RootDir/Legio.Runner/Legio.Runner.csproj" `
    -c Release `
    -r linux-x64 `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:EnableCompressionInSingleFile=true `
    -p:PublishDocumentationFile=false `
    -p:DebugType=none `
    -o "$OutDir/linux-x64"

Write-Host ""
Write-Host "Ready executables:"
Write-Host "  Windows : $OutDir/win-x64/Legio.Runner.exe"
Write-Host "  Linux   : $OutDir/linux-x64/Legio.Runner"
