param(
    [string]$RuntimeIdentifier = "win-x64",
    [string]$OutputDirectory = "",
    [string]$WorkDirectory = ""
)

$ErrorActionPreference = "Stop"
if ($RuntimeIdentifier -notlike "win-*") {
    throw "Build Windows NativeAOT libraries on Windows; use build.sh on Linux."
}

$buildRoot = Join-Path (Split-Path $PSScriptRoot -Parent) "MNX_Builds"
if (-not $OutputDirectory) {
    $OutputDirectory = Join-Path $buildRoot "ext.format.hdd.vmdk/$RuntimeIdentifier"
}
if (-not $WorkDirectory) {
    $WorkDirectory = Join-Path $buildRoot "ext.format.hdd.vmdk/.build/$RuntimeIdentifier"
}
New-Item -ItemType Directory -Force -Path $OutputDirectory, $WorkDirectory | Out-Null
$OutputDirectory = (Resolve-Path $OutputDirectory).Path
$WorkDirectory = (Resolve-Path $WorkDirectory).Path

# Keep compiler intermediates and debugging files outside the plugin output.
dotnet publish (Join-Path $PSScriptRoot "ext.format.hdd.vmdk.csproj") `
    -c Release -r $RuntimeIdentifier `
    --artifacts-path (Join-Path $WorkDirectory "artifacts") `
    -o (Join-Path $WorkDirectory "publish")
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}
Copy-Item (Join-Path $WorkDirectory "publish/ext.format.hdd.vmdk.mnxp") `
    (Join-Path $OutputDirectory "ext.format.hdd.vmdk.mnxp") -Force
Write-Host "Plugin: $(Join-Path $OutputDirectory 'ext.format.hdd.vmdk.mnxp')"
