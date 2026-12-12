param(
    [string]$Runtime = "win-x64",
    [string]$Output = ""
)

$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
if ([string]::IsNullOrWhiteSpace($Output)) {
    $Output = Join-Path $root "artifacts/aot-$Runtime"
}

dotnet publish (Join-Path $root "src/PostAwa/PostAwa.csproj") `
    -c Release `
    -r $Runtime `
    -p:PublishAot=true `
    -p:StripSymbols=true `
    -o $Output

$exe = Join-Path $Output "PostAwa.exe"
if (Test-Path $exe) {
    $size = [math]::Round((Get-Item $exe).Length / 1MB, 1)
    Write-Host "AOT package: $exe ($size MB)"
}
