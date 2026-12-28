# Builds ChatGPT Multi-Accounts for Windows into windows\dist:
#   ChatGPTMultiAccounts.exe                     one file, .NET included, Windows 10/11 x64
#   ChatGPTMultiAccounts-<version>-windows-x64.zip
#   inspect-codex.ps1 and SHA256SUMS.txt
# Runs the core tests first. Needs the .NET 8 SDK.
$ErrorActionPreference = 'Stop'
$windows = Split-Path -Parent $PSScriptRoot
$project = Join-Path $windows 'ChatGPTMultiAccounts\ChatGPTMultiAccounts.csproj'
$dist = Join-Path $windows 'dist'

dotnet run --project (Join-Path $windows 'CoreTests') -c Release
if ($LASTEXITCODE -ne 0) { throw 'Core tests failed.' }

if (Test-Path -LiteralPath $dist) {
    $item = Get-Item -LiteralPath $dist
    if ($item.Parent.FullName -ne $windows -or $item.Name -ne 'dist' -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Unexpected output directory.'
    }
}
dotnet publish $project -c Release -r win-x64 --self-contained true -o $dist `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none -p:GenerateDocumentationFile=false -p:IncludeSourceRevisionInInformationalVersion=false
if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }

$version = ([xml](Get-Content $project)).Project.PropertyGroup.Version | Select-Object -First 1
$zip = Join-Path $dist "ChatGPTMultiAccounts-$version-windows-x64.zip"
Compress-Archive -Path (Join-Path $dist 'ChatGPTMultiAccounts.exe') -DestinationPath $zip -Force
$inspect = Join-Path $dist 'inspect-codex.ps1'
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'inspect-codex.ps1') -Destination $inspect
@($zip, $inspect) | ForEach-Object {
    '{0}  {1}' -f (Get-FileHash -LiteralPath $_ -Algorithm SHA256).Hash.ToLowerInvariant(), (Split-Path -Leaf $_)
} | Set-Content -LiteralPath (Join-Path $dist 'SHA256SUMS.txt') -Encoding Ascii
Get-ChildItem $dist | Select-Object Name, @{ n = 'MB'; e = { [math]::Round($_.Length / 1MB, 1) } }
