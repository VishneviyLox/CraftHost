# Verify SemVer and version consistency before a release build or tag.
param([string]$ExpectedVersion = "")

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

[xml]$csproj = Get-Content (Join-Path $root 'src\CraftHost\CraftHost.csproj') -Raw -Encoding UTF8
$csprojVersion = [string]$csproj.Project.PropertyGroup.Version

$issRaw = Get-Content (Join-Path $root 'installer\CraftHost.iss') -Raw -Encoding UTF8
if ($issRaw -notmatch '#define\s+MyAppVersion\s+"([^"]+)"') { throw 'MyAppVersion not found in installer\CraftHost.iss' }
$issVersion = $Matches[1]

$xamlRaw = Get-Content (Join-Path $root 'src\CraftHost\MainWindow.xaml') -Raw -Encoding UTF8
if ($xamlRaw -notmatch 'Text="v(\d+\.\d+\.\d+)"') { throw 'Version badge Text="vX.Y.Z" not found in MainWindow.xaml' }
$xamlVersion = $Matches[1]

$semVer = '^\d+\.\d+\.\d+$'
foreach ($v in @($csprojVersion, $issVersion, $xamlVersion)) {
    if ($v -notmatch $semVer) { throw "Version '$v' is not strict SemVer X.Y.Z" }
}
if ($csprojVersion -ne $issVersion -or $csprojVersion -ne $xamlVersion) {
    throw "Version mismatch: csproj=$csprojVersion, installer=$issVersion, UI=$xamlVersion"
}
if ($ExpectedVersion -and $ExpectedVersion -ne $csprojVersion) {
    throw "Expected version $ExpectedVersion, actual $csprojVersion"
}

$tagName = "v$csprojVersion"
$tags = @(git tag --list $tagName 2>$null)
if ($LASTEXITCODE -eq 0 -and $tags -contains $tagName) {
    Write-Host "Note: Git tag $tagName already exists in repository."
}

Write-Host "OK: CraftHost version $csprojVersion (SemVer $csprojVersion, tag $tagName) is consistent in csproj, installer and UI."
