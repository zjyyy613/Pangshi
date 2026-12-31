#Requires -Version 7.0
# Build and check the Windows binary locally. No Git operation or upload.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Destination)
$ErrorActionPreference='Stop'
if(!$IsWindows){throw 'Windows is required for the WPF self-check'}
$root=(Resolve-Path "$PSScriptRoot/..").Path
$dest=[IO.Path]::GetFullPath($Destination)
if(Test-Path -LiteralPath $dest){throw 'Use a new destination'}
$work=Join-Path $root ('src/bin/preview-'+[guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($work)
Push-Location -LiteralPath $root
try{
    $project='src/WTG0.SelectionProbe.csproj'
    $flags=@('-r','win-x64','-p:SelfContained=true','-p:PublishSingleFile=true',
        '-p:IncludeNativeLibrariesForSelfExtract=true','-p:EnableCompressionInSingleFile=true')
    dotnet restore $project @flags
    if($LASTEXITCODE){throw 'Runtime restore failed'}
    $assets=Get-Content -LiteralPath 'src/obj/project.assets.json' -Raw | ConvertFrom-Json -AsHashtable
    $packages=$assets.project.frameworks.Values | ForEach-Object { $_.downloadDependencies }
    $notice=[Text.StringBuilder]::new()
    $documents=[ordered]@{
        'Microsoft.NETCore.App.Runtime.win-x64'=@('LICENSE.TXT','THIRD-PARTY-NOTICES.TXT')
        'Microsoft.WindowsDesktop.App.Runtime.win-x64'=@('LICENSE')
    }
    foreach($name in $documents.Keys){
        $pack=@($packages | Where-Object name -eq $name)
        if($pack.Count -ne 1 -or $pack[0].version -notmatch '^\[([^,]+), \1\]$'){throw "Review runtime version for $name"}
        $version=$Matches[1]
        foreach($doc in $documents[$name]){
            $file=$assets.packageFolders.Keys | ForEach-Object { Join-Path $_ "$($name.ToLowerInvariant())/$version/$doc" } |
                Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
            if(!$file){throw "Missing $name $doc"}
            $text=[IO.File]::ReadAllText($file)
            if($text.Length -lt 1000){throw "Truncated $name $doc"}
            [void]$notice.AppendLine("$name $version — $doc").AppendLine($text).AppendLine()
        }
    }
    $sdk=@($packages | Where-Object name -eq 'Microsoft.Windows.SDK.NET.Ref')
    if($sdk.Count -ne 1){throw 'Review SDK runtime dependencies'}
    [void]$notice.AppendLine("Microsoft.Windows.SDK.NET.Ref $($sdk[0].version) — Microsoft.Windows.SDK.NET.dll, WinRT.Runtime.dll")
    [void]$notice.AppendLine('Windows SDK terms: https://aka.ms/WinSDKLicenseURL')
    $terms=Join-Path $work 'runtime-notices.txt'
    [IO.File]::WriteAllText($terms,$notice.ToString())
    dotnet publish $project -c Release --no-restore @flags "-p:RuntimeNoticePath=$terms" -p:DebugType=None -warnaserror -o "$work/stage"
    if($LASTEXITCODE){throw 'Publish failed'}
    $testDir=Join-Path $work 'standalone'
    [void][IO.Directory]::CreateDirectory($testDir)
    $exe=Join-Path $testDir 'Pangshi-2.2.1-win-x64.exe'
    [IO.File]::Copy("$work/stage/WTG0.SelectionProbe.exe",$exe,$false)
    $start=[Diagnostics.ProcessStartInfo]::new($exe)
    $start.UseShellExecute=$false
    $start.WorkingDirectory=$testDir
    $start.Arguments='--self-check'
    $start.Environment['DOTNET_BUNDLE_EXTRACT_BASE_DIR']=Join-Path $work 'bundle'
    $process=[Diagnostics.Process]::Start($start)
    try{
        if(!$process.WaitForExit(60000)){throw 'Self-check timed out'}
        if($process.ExitCode){throw "Self-check failed ($($process.ExitCode))"}
    }finally{$process.Dispose()}
    [void][IO.Directory]::CreateDirectory($dest)
    $final=Join-Path $dest ([IO.Path]::GetFileName($exe))
    [IO.File]::Copy($exe,$final,$false)
    $sha=(Get-FileHash -LiteralPath $final).Hash
    if($sha -ne (Get-FileHash -LiteralPath $exe).Hash){throw 'Delivery copy differs'}
    "PASS offline single-file startup, WPF layout, local dictionary, pronunciation and bundled notices"
    "SHA256 $sha  $final"
}finally{Pop-Location}
