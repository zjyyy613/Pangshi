#Requires -Version 7.0
# Local verification, never commits, tags, uploads or launches the installed app.
[CmdletBinding()]
param([switch]$Desktop, [switch]$Live, [switch]$SingleFile, [switch]$NoRestore)

$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Use Windows with an interactive desktop for the full gate.' }
$root = Split-Path -Parent $PSScriptRoot
$logs = Join-Path $root ('src/bin/gate-' + [guid]::NewGuid().ToString('N'))

function Invoke-CheckedProgram([string]$Name, [string]$Program, [string[]]$Arguments, [int]$Minimum = 0) {
    $path = Join-Path $logs "$Name.log"
    & $Program @Arguments 2>&1 | Tee-Object -FilePath $path | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "$Name failed with exit code $LASTEXITCODE" }
    $passes = @(Select-String -LiteralPath $path -Pattern '^PASS ').Count
    if ($passes -lt $Minimum -or (Select-String -LiteralPath $path -Pattern '^FAIL ')) {
        throw "$Name incomplete ($passes groups)"
    }
    if ($Minimum) { Write-Host "$Name passed $passes groups" }
}

function Get-GateFiles([string]$Folder, [string]$Prefix = '') {
    foreach ($entry in ([IO.DirectoryInfo]::new($Folder)).EnumerateFileSystemInfos()) {
        if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw 'Review symbolic links and junctions before building.'
        }
        if (!$Prefix -and $hasGit -and $entry.Name -eq '.git') { continue }
        if ($entry -is [IO.DirectoryInfo]) {
            if ($entry.Name -in 'bin', 'obj') { continue }
            Get-GateFiles $entry.FullName "$Prefix$($entry.Name)/"
        }
        elseif ($Prefix -or $entry.Name -cne 'SOURCE.sha256') { "$Prefix$($entry.Name)" }
    }
}

function Assert-GateManifest([byte[]]$Bytes, [string[]]$Paths) {
    $content = [Text.UTF8Encoding]::new($false, $true).GetString($Bytes)
    $lines = [IO.StringReader]::new($content)
    $expected = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
    try {
        while ($null -ne ($line = $lines.ReadLine())) {
            if ($line -cnotmatch '\A([0-9a-f]{64})  ([^\\:/\s][^\\:\x00-\x1f]*)\z') {
                throw 'Invalid SOURCE.sha256 line. Use UTF-8 without BOM, lowercase SHA-256, two spaces and a relative path.'
            }
            if (!$expected.TryAdd($Matches[2], $Matches[1])) { throw 'Duplicate SOURCE.sha256 path.' }
        }
    }
    finally { $lines.Dispose() }
    if (!$Paths.Count -or $expected.Count -ne $Paths.Count) { throw 'SOURCE.sha256 file count mismatch.' }
    # Only open files discovered under this root. Manifest entries never become filesystem commands.
    foreach ($path in $Paths) {
        if (!$expected.ContainsKey($path)) { throw 'Unexpected file or missing SOURCE.sha256 entry.' }
        $actual = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -cne $expected[$path]) { throw "Source checksum mismatch for $path" }
    }
}

Push-Location -LiteralPath $root
try {
    $hasGit = Test-Path -LiteralPath '.git'
    $sources = @(Get-GateFiles $root)
    if ($hasGit) {
        $gitArgs = @('--git-dir=.git', '--work-tree=.', '-c', 'core.quotepath=false')
        $tracked = @(git @gitArgs ls-files)
        if ($LASTEXITCODE) { throw 'Cannot inspect git index' }
        $required = '^(?:(?:src|tests|tools|\.github)/|(?:TERMS\.md|global\.json|nuget\.config|Directory\.(?:Build|Packages)\..+|[^/]+\.(?:props|targets|csproj|slnx?))$)'
        $index = [Collections.Generic.HashSet[string]]::new([string[]]($tracked -match $required), [StringComparer]::Ordinal)
        if (!$index.SetEquals([string[]]($sources -match $required))) {
            throw 'Missing or untracked build, resource, test, tool or CI input. Review git status and ignored inputs.'
        }
        $mode = 'git'
    }
    else {
        $manifest = Join-Path $root 'SOURCE.sha256'
        Assert-GateManifest ([IO.File]::ReadAllBytes($manifest)) $sources
        $tracked = $sources
        $mode = 'SOURCE.sha256'
    }
    if ($tracked -match '(?i)(^|/)(bin|obj|\.vs|gemini-review-pack)(/|$)|(^|/)(\.env(\..*)?|library\.json(\.note\.pending)?|ocr-debug\.log|(?:capture-|rewrite-)?hotkey\.txt)$|\.(pfx|pem|key|exe|zip|dmp|draft|readinglab-write\.lock)$') {
        throw 'Unexpected credentials, user files or build artifacts in source inputs. Review filenames privately.'
    }

    $files = $sources | Where-Object { $_ -match '\.(cs|ps1|xaml|csproj|yml|md|txt)$' -and (Test-Path -LiteralPath $_ -PathType Leaf) }
    $risk = '-----BEGIN (?:[A-Z]+ )?PRIVATE KEY-----|(?:sk-[a-zA-Z0-9_-]{32,}|gh[pousr]_[a-zA-Z0-9]{30,}|github_pat_[a-zA-Z0-9_]{50,})'
    if (Select-String -LiteralPath $files -Pattern $risk -CaseSensitive -Quiet) { throw 'Potential credential detected. Do not share logs or source until reviewed.' }
    if (Select-String -LiteralPath ($files -match '\.csproj$') -Pattern '<PackageReference\b' -Quiet) { throw 'Review new package dependencies' }

New-Item -ItemType Directory -Path $logs | Out-Null
Write-Host "Evidence directory $logs"

    "PASS $mode artifact names, source token patterns, direct NuGet checks ($($files.Count) text files)" |
        Tee-Object -FilePath "$logs/security.log"
    if ($hasGit) {
        git @gitArgs rev-parse HEAD | Set-Content "$logs/head.txt"
        if ($LASTEXITCODE) { throw 'Cannot read git HEAD' }
        git @gitArgs status --short --branch | Set-Content "$logs/status.txt"
        if ($LASTEXITCODE) { throw 'Cannot read git status' }
    }
    else {
        "SOURCE.sha256 $((Get-FileHash -LiteralPath $manifest -Algorithm SHA256).Hash)" | Set-Content "$logs/head.txt"
        "Verified $($sources.Count) source files without Git." | Set-Content "$logs/status.txt"
    }
    Get-FileHash -LiteralPath $sources -Algorithm SHA256 | Export-Csv "$logs/inputs.csv" -NoTypeInformation
    $project = 'tests/Smoke/Smoke.csproj'
    if (!$NoRestore) { Invoke-CheckedProgram restore dotnet @('restore', $project) }
    Invoke-CheckedProgram build dotnet @('build', $project, '-c', 'Release', '--no-restore', '-warnaserror')
    $smoke = Join-Path $root 'tests/Smoke/bin/Release/net10.0-windows10.0.19041.0/Smoke.exe'
    $flags = @('--quick')
    $minimum = 73
    if ($Desktop) {
        $flags += @('--hotkey','--selection-timeout','--ocr','--voice')
        $minimum += 7
    }
    if ($Live) {
        Write-Host 'Sending fixed samples Hello world and 你好世界 to MyMemory.'
        $flags += '--live'
        $minimum += 2
    }
    Invoke-CheckedProgram smoke $smoke $flags $minimum
    Invoke-CheckedProgram review $smoke @('--review', "$logs/images") 41
    Invoke-CheckedProgram drafts $smoke @('--fr01', "$logs/draft-images") 45
    if ($Desktop) { Invoke-CheckedProgram performance $smoke @('--performance') }
    if ($SingleFile) {
        & "$PSScriptRoot/Test-IsolatedSingleFile.ps1" -Root $root -Output $logs | Tee-Object -FilePath "$logs/startup.log"
    }
    Write-Host "Automated checks finished. Desktop=$Desktop Live=$Live SingleFile=$SingleFile"
    Write-Host 'Review BLOCKED lines separately. Offline checks do not prove desktop compatibility, rights or clean-machine behavior.'
}
finally { Pop-Location }
