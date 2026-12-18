<#
.SYNOPSIS
  Builds the driver and the desktop app and writes the internal test package (ZIP).

.DESCRIPTION
  1. Checks that both repositories are committed (unless -AllowDirty).
  2. Builds Cognex-VisionPro-AGI\VppDriver and VppEasyBuilder, Release x64.
  3. Runs the offline tests (driver tests/BlobArea, app tests/CopilotIntegration) unless -SkipTests.
  4. Stages the app without Cognex*.dll, license.key, *.pdb or *.bak, adds the knowledge base
     and the package readme, checks required and forbidden files.
  5. Writes VisionProCopilot/... entries with '/' separators (PowerShell 5 Compress-Archive writes '\').

  Execution policy blocks .ps1 files on some machines. Run it as:
    powershell -ExecutionPolicy Bypass -File .\build.ps1 -Contact "Name <mail>"

.PARAMETER DriverRepo  Cognex-VisionPro-AGI checkout. Default: ..\Cognex-VisionPro-AGI
.PARAMETER KnowledgeBase  visionpro_all.db to ship. Default: driver Release folder, then %TEMP%\vprohelp\visionpro_all.db
.PARAMETER Contact  Replaces the contact placeholder in the readme.
.PARAMETER Output  Folder for the ZIP. Default: .\dist
#>
param(
    [string]$DriverRepo = (Join-Path $PSScriptRoot '..\Cognex-VisionPro-AGI'),
    [string]$Dotnet = '',
    [string]$KnowledgeBase = '',
    [string]$Contact = '',
    [string]$Output = (Join-Path $PSScriptRoot 'dist'),
    [switch]$SkipTests,
    [switch]$AllowDirty
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0

function Step([string]$text) { Write-Host "==> $text" -ForegroundColor Cyan }
function Fail([string]$text) { throw "build.ps1: $text" }

function Invoke-Checked([string]$exe, [string[]]$arguments, [string]$what) {
    & $exe @arguments
    if ($LASTEXITCODE -ne 0) { Fail "$what failed (exit $LASTEXITCODE)." }
}

function Get-Commit([string]$repo) {
    $sha = (& git -C $repo rev-parse --short HEAD).Trim()
    $branch = (& git -C $repo rev-parse --abbrev-ref HEAD).Trim()
    $dirty = (& git -C $repo status --porcelain --untracked-files=no)
    if ($dirty -and -not $AllowDirty) { Fail "$repo has uncommitted changes. Commit them or pass -AllowDirty." }
    $suffix = ''
    if ($dirty) { $suffix = '+dirty' }
    return "$branch $sha$suffix"
}

$app = $PSScriptRoot
$DriverRepo = (Resolve-Path $DriverRepo).Path
$driverProject = Join-Path $DriverRepo 'VppDriver\VppDriver.csproj'
if (-not (Test-Path $driverProject)) { Fail "Driver project not found: $driverProject. Pass -DriverRepo." }

# dotnet SDK 8: parameter, PATH, then the Kiro CLI copy.
if (-not $Dotnet) {
    $found = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($found) { $Dotnet = $found.Source }
    elseif (Test-Path "$env:LOCALAPPDATA\Kiro-Cli\tools\dotnet\dotnet.exe") { $Dotnet = "$env:LOCALAPPDATA\Kiro-Cli\tools\dotnet\dotnet.exe" }
    else { Fail 'dotnet not found. Pass -Dotnet <path to dotnet.exe>.' }
}

Step 'Checking repositories'
$appCommit = Get-Commit $app
$driverCommit = Get-Commit $DriverRepo
Write-Host "    app    $appCommit"
Write-Host "    driver $driverCommit"

Step 'Building driver (Release x64)'
$msbuildArgs = @('msbuild', $driverProject, '/t:Rebuild', '/p:Configuration=Release', '/p:Platform=x64', '-nologo', '-v:m')
# Without a .NET Framework 4.8 Developer Pack, use the reference-assembly NuGet package.
$refs = Join-Path $env:USERPROFILE '.nuget\packages\microsoft.netframework.referenceassemblies.net48\1.0.3\build'
if (Test-Path $refs) { $msbuildArgs += "/p:TargetFrameworkRootPath=$refs\" }
Invoke-Checked $Dotnet $msbuildArgs 'Driver build'
$driverOut = Join-Path $DriverRepo 'VppDriver\bin\x64\Release'

Step 'Building app (Release x64)'
Invoke-Checked $Dotnet @('build', (Join-Path $app 'VppEasyBuilder.csproj'), '-c', 'Release', '-p:Platform=x64', "-p:VppDriverOutputDir=$driverOut", '--no-incremental', '-nologo', '-v:m') 'App build'
$appOut = Join-Path $app 'bin\x64\Release\net48'

if (-not $SkipTests) {
    Step 'Running driver tests'
    Invoke-Checked $Dotnet @('run', '--project', (Join-Path $DriverRepo 'tests\BlobArea\BlobArea.csproj')) 'Driver tests'
    Step 'Running app tests (offline)'
    Invoke-Checked $Dotnet @('build', (Join-Path $app 'tests\CopilotIntegration\CopilotIntegration.csproj'), '-c', 'Release', '-nologo', '-v:q') 'App test build'
    Invoke-Checked (Join-Path $app 'tests\CopilotIntegration\bin\Release\net48\CopilotIntegration.exe') @() 'App tests'
}

Step 'Staging files'
if (-not $KnowledgeBase) {
    foreach ($candidate in @((Join-Path $driverOut 'visionpro_all.db'), (Join-Path $env:TEMP 'vprohelp\visionpro_all.db'))) {
        if (Test-Path $candidate) { $KnowledgeBase = $candidate; break }
    }
}
if (-not $KnowledgeBase -or -not (Test-Path $KnowledgeBase)) {
    Fail 'Knowledge base not found. Rebuild it with vpro_doc\build_kb_all.py --docs_dir or pass -KnowledgeBase.'
}
$stage = Join-Path $env:TEMP ('VisionProCopilot-pkg-' + [guid]::NewGuid().ToString('N'))
$root = Join-Path $stage 'VisionProCopilot'
New-Item -ItemType Directory -Path $root | Out-Null
$excluded = @('Cognex*.dll', 'license.key', '*.pdb', '*.bak', '*.bak-*', 'visionpro_all.db*')
foreach ($file in Get-ChildItem $appOut -Recurse -File) {
    $skip = $false
    foreach ($pattern in $excluded) { if ($file.Name -like $pattern) { $skip = $true } }
    if ($skip) { continue }
    $relative = $file.FullName.Substring($appOut.Length).TrimStart('\')
    $target = Join-Path $root $relative
    New-Item -ItemType Directory -Path (Split-Path $target) -Force | Out-Null
    Copy-Item $file.FullName $target
}
Copy-Item $KnowledgeBase (Join-Path $root 'driver\visionpro_all.db')

$build = "$(Get-Date -Format 'yyyy-MM-dd'), VppEasyBuilder $appCommit, Cognex-VisionPro-AGI $driverCommit"
if (-not $Contact) {
    $Contact = '<Name/E-Mail eintragen - enter name/e-mail - 填写姓名/邮箱>'
    Write-Warning 'No -Contact given; the readme keeps a placeholder.'
}
$readme = (Get-Content (Join-Path $app 'packaging\README-package.txt') -Raw -Encoding UTF8).Replace('{{BUILD}}', $build).Replace('{{CONTACT}}', $Contact)
# BOM so that older Notepad versions show the Chinese and German text correctly.
[IO.File]::WriteAllText((Join-Path $root 'LIESMICH - README - 说明.txt'), $readme.Replace("`r`n", "`n").Replace("`n", "`r`n"), (New-Object Text.UTF8Encoding $true))

Step 'Checking the package'
$required = @('VppEasyBuilder.exe', 'VppEasyBuilder.exe.config', 'assets\skills\visionpro-expert\skill.md',
    'driver\VppDriver.exe', 'driver\review-tools.json', 'driver\visionpro-expert.md', 'driver\visionpro_all.db',
    'driver\e_sqlite3.dll', 'driver\Microsoft.Data.Sqlite.dll')
foreach ($name in $required) { if (-not (Test-Path (Join-Path $root $name))) { Fail "Missing $name in the package." } }
$files = @(Get-ChildItem $root -Recurse -File)
foreach ($file in $files) {
    if ($file.Name -like 'Cognex*.dll' -or $file.Name -eq 'license.key' -or $file.Extension -eq '.pdb' -or $file.Extension -eq '.bak') {
        Fail "Forbidden file in the package: $($file.FullName)"
    }
}
$review = Get-Content (Join-Path $root 'driver\review-tools.json') -Raw | ConvertFrom-Json
if (@($review) -notcontains 'vpp_inspect') { Fail 'driver\review-tools.json is outdated (no vpp_inspect).' }

Step 'Writing ZIP'
New-Item -ItemType Directory -Path $Output -Force | Out-Null
$sha = ($appCommit -split ' ')[1] -replace '\+dirty', '-dirty'
$zip = Join-Path (Resolve-Path $Output).Path ("VisionProCopilot-copilot-{0}-{1}.zip" -f (Get-Date -Format 'yyyyMMdd'), $sha)
if (Test-Path $zip) { Remove-Item $zip }
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::Open($zip, [IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($file in $files) {
        $entry = 'VisionProCopilot/' + $file.FullName.Substring($root.Length + 1).Replace('\', '/')
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $file.FullName, $entry, [IO.Compression.CompressionLevel]::Optimal) | Out-Null
    }
}
finally { $archive.Dispose() }
Remove-Item $stage -Recurse -Force

$check = [IO.Compression.ZipFile]::OpenRead($zip)
try {
    $backslash = @($check.Entries | Where-Object { $_.FullName.Contains('\') })
    if ($backslash.Count -gt 0) { Fail "ZIP entries with '\': $($backslash[0].FullName)" }
    $count = $check.Entries.Count
}
finally { $check.Dispose() }
$hash = (Get-FileHash $zip -Algorithm SHA256).Hash
$size = [math]::Round((Get-Item $zip).Length / 1MB, 1)
Write-Host ''
Write-Host "Package: $zip" -ForegroundColor Green
Write-Host "  $count files, $size MB, SHA256 $hash"
Write-Host "  Build: $build"
