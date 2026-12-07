param(
    [ValidateSet("win-x64", "win-arm64")]
    [string]$Runtime = "win-x64",
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$PublishDir = Join-Path $RepoRoot "publish\$Runtime"

Write-Host "==> Restoring dependencies..." -ForegroundColor Cyan
dotnet restore (Join-Path $RepoRoot "LampaBox.sln")

if (-not $SkipTests) {
    Write-Host "==> Running unit tests..." -ForegroundColor Cyan
    dotnet test (Join-Path $RepoRoot "src\LampaBox.Tests\LampaBox.Tests.csproj") -c Release --no-restore
}

Write-Host "==> Publishing single-file Windows executable ($Runtime)..." -ForegroundColor Cyan
dotnet publish (Join-Path $RepoRoot "src\LampaBox.App\LampaBox.App.csproj") `
    -c Release `
    -r $Runtime `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -o $PublishDir

Write-Host "==> Done! Executable ready at: $PublishDir\LampaBox.exe" -ForegroundColor Green
