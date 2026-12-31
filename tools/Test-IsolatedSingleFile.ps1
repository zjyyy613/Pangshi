# Build an instrumented copy only. No shipping binary or user profile is launched.
param([Parameter(Mandatory)][string]$Root,[Parameter(Mandatory)][string]$Output)
$ErrorActionPreference='Stop'
$work=Join-Path $Output ('probe-'+[guid]::NewGuid().ToString('N'))
$source=Join-Path $work src
$run=Join-Path $work empty
New-Item -ItemType Directory $source,$run|Out-Null
Copy-Item -LiteralPath (Join-Path $Root 'TERMS.md') -Destination $work
foreach($item in 'Assets','Core','Data','UI','app.manifest','App.xaml','App.xaml.cs','WTG0.SelectionProbe.csproj'){
    Copy-Item -LiteralPath (Join-Path $Root "src/$item") -Destination $source -Recurse
}
$app=Join-Path $source 'App.xaml.cs'
$code=(Get-Content $app -Raw).Replace('Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)','AppContext.BaseDirectory').Replace('"ReadingLabProfile"','"fixture-profile"').Replace('Local\ReadingLab-Singleton','Local\ReadingLab-Gate-'+[guid]::NewGuid().ToString('N'))
if($code.Contains('LocalApplicationData') -or !$code.Contains('"fixture-profile"') -or $code.Contains('Local\ReadingLab-Singleton')){throw 'Isolation guard'}
# Keep the native registrations but do not respond to user gestures.
$code=$code.Replace('_hotkey.Triggered += QueueSelectionRead;', '').Replace('_captureHotkey.Triggered += QueueRegionCapture;', '').Replace('_rewriteHotkey.Triggered += QueueInlineRewrite;', '').Replace('_tripleSpace.Triggered += QueueInlineRewrite;', '')
$code=$code.Replace('LoadGesture(SettingsPath, HotkeyGesture.AltQ)','new HotkeyGesture(System.Windows.Input.ModifierKeys.Control | System.Windows.Input.ModifierKeys.Shift, System.Windows.Input.Key.F21)').Replace('LoadGesture(CaptureSettingsPath, DefaultCaptureHotkey)','new HotkeyGesture(System.Windows.Input.ModifierKeys.Control | System.Windows.Input.ModifierKeys.Shift, System.Windows.Input.Key.F20)').Replace('LoadGesture(RewriteSettingsPath, DefaultRewriteHotkey)','new HotkeyGesture(System.Windows.Input.ModifierKeys.Control | System.Windows.Input.ModifierKeys.Shift, System.Windows.Input.Key.F19)')
$probe=@"
        if (_tray is not { Visible: true } || _tray.Icon is null ||
            _tray.Icon != _trayIcon || _tray.Icon.Handle == IntPtr.Zero) throw new InvalidOperationException("Tray icon missing");
        if (!startInBackground)
        {
            var gateWindow=EnsureMainWindow();
            gateWindow.WindowStartupLocation=System.Windows.WindowStartupLocation.Manual;
            gateWindow.Left=-3200;
            gateWindow.Top=20;
            gateWindow.ContentRendered += (_,_) =>
            {
                [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SendMessageW")]
                static extern IntPtr GetIcon(IntPtr hwnd, uint message, IntPtr kind, IntPtr dpi);
                var hwnd = new System.Windows.Interop.WindowInteropHelper(gateWindow).Handle;
                const uint WM_GETICON = 0x007F;
                if (!gateWindow.ShowInTaskbar || gateWindow.Icon is null ||
                    GetIcon(hwnd, WM_GETICON, IntPtr.Zero, IntPtr.Zero) == IntPtr.Zero ||
                    GetIcon(hwnd, WM_GETICON, new IntPtr(1), IntPtr.Zero) == IntPtr.Zero)
                    throw new InvalidOperationException("Missing native taskbar window icon");
                File.WriteAllText(Path.Combine(AppContext.BaseDirectory,"ready"),"rendered, WM_GETICON small/large and tray");
            };
            gateWindow.Show();
        }
        else File.WriteAllText(Path.Combine(AppContext.BaseDirectory,"ready"),"tray icon");
        var end=new System.Windows.Threading.DispatcherTimer { Interval=TimeSpan.FromMilliseconds(250) };
        end.Tick+=(_,_)=>{ if(File.Exists(Path.Combine(AppContext.BaseDirectory,"stop"))){end.Stop(); Shutdown();} };
        end.Start();
"@
$code=$code -replace 'if \(!startInBackground\)\s*\{\s*OpenMain\(\);\s*\}',$probe
if (!$code.Contains('gateWindow.ContentRendered') -or $code -match 'Triggered\s*\+=\s*Queue(SelectionRead|RegionCapture|InlineRewrite)' -or
    $code -match 'LoadGesture\((SettingsPath|CaptureSettingsPath|RewriteSettingsPath),'){throw 'Startup changed; inspect probe'}
Set-Content -LiteralPath $app -Value $code -Encoding utf8
$hot=Join-Path $source 'Core/HotkeyService.cs'
Set-Content -LiteralPath $hot -Value ((Get-Content $hot -Raw).Replace('ReadingLab-HotkeySink','ReadingLab-GateSink').Replace('ReadingLab.ReadingLabProfile.Activate','ReadingLab.Gate.Activate')) -Encoding utf8
$copiedFiles = @(Get-ChildItem -LiteralPath $source -Recurse -File -Filter '*.cs')
if (Select-String -LiteralPath $copiedFiles.FullName -Pattern 'LocalApplicationData|%LocalAppData%|Environment\.GetFolderPath' -Quiet) {
    throw 'Review new data paths before running the isolated probe.'
}
dotnet publish $source -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o "$work/stage"
if($LASTEXITCODE){throw 'Probe publish failed'}
$exe=Join-Path $run 'Probe.exe'
Copy-Item -LiteralPath "$work/stage/WTG0.SelectionProbe.exe" -Destination $exe
foreach($mode in 'window','tray'){
    $profile=Join-Path $run $mode
    New-Item -ItemType Directory $profile|Out-Null
    $path=Join-Path $profile 'Probe.exe'
    Copy-Item $exe $path
    $start=[Diagnostics.ProcessStartInfo]::new($path)
    $start.WorkingDirectory=$profile
    $start.UseShellExecute=$false
    $start.WindowStyle='Hidden'
    $start.EnvironmentVariables['DOTNET_BUNDLE_EXTRACT_BASE_DIR']=(Join-Path $profile 'bundle')
    if($mode -eq 'tray'){$start.Arguments='--tray'}
    $clock=[Diagnostics.Stopwatch]::StartNew()
    $p=[Diagnostics.Process]::Start($start)
    try{
        while(!(Test-Path "$profile/ready") -and !$p.HasExited -and $clock.ElapsedMilliseconds -lt 30000){Start-Sleep -Milliseconds 10}
        if(!(Test-Path "$profile/ready") -or $p.HasExited){throw "Probe failed $mode"}
        "$mode first isolated start ms="+$clock.ElapsedMilliseconds
        "PASS $(Get-Content -LiteralPath "$profile/ready" -Raw)"
        Start-Sleep -Seconds 2
        $p.Refresh()
        $t=$p.TotalProcessorTime
        $clock.Restart()
        if($mode -eq 'tray'){Start-Sleep -Seconds 10}else{Start-Sleep -Seconds 1}
        $p.Refresh()
        "$mode CPU one-core={0:N3}% WS={1:N1}MiB private={2:N1}MiB" -f (100*($p.TotalProcessorTime-$t).TotalSeconds/$clock.Elapsed.TotalSeconds),($p.WorkingSet64/1MB),($p.PrivateMemorySize64/1MB)
    }finally{
        Set-Content "$profile/stop" 'stop'
        if(!$p.WaitForExit(8000)){throw 'Probe did not stop'}
        if($p.ExitCode){throw "Probe exit $($p.ExitCode)"}
    }
}
