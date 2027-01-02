param([switch]$Test, [switch]$Release)
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    $framework = Join-Path ${env:ProgramFiles(x86)} 'Reference Assemblies\Microsoft\Framework\.NETFramework\v4.8'
    $compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    $refs = foreach ($name in @('mscorlib','System','System.Core','System.Windows.Forms','System.Drawing',
            'System.Xml','Microsoft.CSharp','System.Management','System.Web.Extensions','System.Security','System.Xaml','Accessibility',
            'System.IO.Compression','System.Speech','System.ServiceProcess','PresentationCore','WindowsBase','UIAutomationClient','UIAutomationTypes')) {
        $path = Join-Path $framework "$name.dll"
        if (!(Test-Path $path)) { $path = Join-Path $framework "WPF\$name.dll" }
        if (!(Test-Path $path)) { throw "Install .NET Framework 4.8 Developer Pack. Missing $name.dll" }
        "/reference:$path"
    }
    function Build-ManagedModule($kind, $outFile, $sources) {
        $defines = if ($outFile -like "*preview.exe") { "/define:PREVIEW" } else { "/define:ORBIT" }
        $icon = if ($kind -eq "winexe" -and !($sources -like "/win32icon:*")) { @("/win32icon:assets/stools.ico") } else { @() }
        & $compiler /nologo /noconfig $defines /nostdlib /codepage:65001 /optimize+ /platform:x64 "/target:$kind" "/out:$outFile" @refs @sources @icon
        if ($LASTEXITCODE) { throw "Compilation failed for $outFile" }
    }
    function Get-CoolingRuntime {
        $directory = Join-Path $PSScriptRoot 'target/cooling-provider'
        New-Item -ItemType Directory -Force $directory | Out-Null
        $archive = Join-Path $directory 'LibreHardwareMonitor-0.9.6.zip'
        $digest = '086d9f1b5a99e643edc2cfaaac16051685b551e4c5ac0b32a57c58c0e529c001'
        if (!(Test-Path -LiteralPath $archive) -or (Get-FileHash -LiteralPath $archive).Hash -ne $digest) {
            $temporary = "$archive.part"
            $url = 'https://github.com/LibreHardwareMonitor/LibreHardwareMonitor/releases/download/v0.9.6/LibreHardwareMonitor.zip'
            try {
                curl.exe --fail --location --proto '=https' --proto-redir '=https' --max-time 60 --max-filesize 6632626 $url -o $temporary
                if ($LASTEXITCODE -or (Get-FileHash -LiteralPath $temporary).Hash -ne $digest) {
                    throw 'LibreHardwareMonitor runtime download or SHA-256 verification failed'
                }
                Move-Item -LiteralPath $temporary -Destination $archive -Force
            } finally { Remove-Item -LiteralPath $temporary -ErrorAction SilentlyContinue }
        }
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $library = 'LibreHardwareMonitorLib.dll'
        $zip = [IO.Compression.ZipFile]::OpenRead($archive)
        try {
            foreach ($entry in $zip.Entries) {
                if ($entry.FullName -ne $entry.Name -or $entry.Name -notmatch '^(LibreHardwareMonitorLib|DiskInfoToolkit|HidSharp|RAMSPDToolkit-NDD|BlackSharp.Core|Microsoft.Bcl\..+|System\..+)\.dll$') { continue }
                $file = Join-Path $directory $entry.Name
                [IO.Compression.ZipFileExtensions]::ExtractToFile($entry,$file,$true)
                "/resource:$file,sTools.Cooling.Runtime.$($entry.Name)"
            }
        } finally { $zip.Dispose() }
        "/reference:$(Join-Path $directory $library)"
        "/reference:$(Join-Path $directory 'HidSharp.dll')"
    }
    function Build-TaskTimerFork {
        $directory = 'target/task-timer-fork'
        $archive = "$directory/TaskTimer-v1.0.0-win.zip"
        $digest = '02ae5eabd14b405ee372304ef290b6e1d2e5c3e558151b5d75011c4aca6ee40e'
        New-Item -ItemType Directory -Force $directory | Out-Null
        if (!(Test-Path -LiteralPath $archive)) {
            $partial = "$archive.part"
            try {
                Invoke-WebRequest -UseBasicParsing -Uri 'https://github.com/alxrouse77/task-timer/releases/download/v1.0.0/TaskTimer-v1.0.0-win.zip' -OutFile $partial
                if ((Get-FileHash -LiteralPath $partial -Algorithm SHA256).Hash -ne $digest) {
                    throw 'Task Timer dependency archive checksum mismatch'
                }
                Move-Item -LiteralPath $partial -Destination $archive
            } finally {
                if (Test-Path -LiteralPath $partial) { Remove-Item -LiteralPath $partial }
            }
        }
        if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $digest) {
            throw 'Task Timer dependency archive checksum mismatch'
        }
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $zip = [IO.Compression.ZipFile]::OpenRead((Resolve-Path $archive).Path)
        $inputs = @('/define:TIMER_FORK','/main:TimerApp.Program','modules/Common.cs','modules/camera/MediaUi.cs',
            'modules/timer/Dial.cs','modules/timer/Presets.cs',
            'modules/timer/TaskCards.cs','modules/timer/TaskSnapshot.cs',
            'modules/timer/fork/Program.cs','modules/timer/fork/Panels.cs','/win32icon:modules/timer/fork/app.ico')
        try {
            foreach ($name in @('Microsoft.Web.WebView2.Core.dll','Microsoft.Web.WebView2.WinForms.dll')) {
                $entry = $zip.GetEntry($name)
                if ($null -eq $entry) { throw "Missing $name in Task Timer dependency archive" }
                $library = Join-Path (Resolve-Path $directory).Path $name
                [IO.Compression.ZipFileExtensions]::ExtractToFile($entry,$library,$true)
                $inputs += "/reference:$library"
            }
        } finally { $zip.Dispose() }
        $program = "$directory/Timer.exe"
        Build-ManagedModule winexe $program $inputs | Out-Host
        return @("/resource:$program,sTools.TimerFork.exe","/resource:$archive,sTools.TimerFork.upstream.zip",
            '/resource:modules/timer/fork/www/index.html,sTools.TimerFork.index.html',
            '/resource:modules/timer/fork/www/app.js,sTools.TimerFork.app.js')
    }
    New-Item -ItemType Directory -Force dist\packages | Out-Null
    $ids = @('audio','battery','brightness')
    $target = 'x86_64-pc-windows-msvc'
    $bin = "target\$target\release"
    cargo build --locked --target $target --target-dir target --release --bin audio --bin battery --bin brightness
    if ($LASTEXITCODE) { throw 'Native module build failed' }
    foreach ($id in $ids) { Copy-Item "$bin\$id.exe" dist\packages }
    $cameraManifest = 'modules/camera/virtual/Cargo.toml'
    cargo build --manifest-path $cameraManifest --locked --target $target --target-dir target --release --lib
    if ($LASTEXITCODE) { throw 'Virtual camera source build failed' }
    $prevSource = $env:STOOLS_CAMERA_DLL
    try {
        $env:STOOLS_CAMERA_DLL = (Resolve-Path "$bin\stools_camera_source.dll").Path
        $digest = (Get-FileHash -LiteralPath $env:STOOLS_CAMERA_DLL -Algorithm SHA256).Hash.ToLowerInvariant()
        Set-Content -LiteralPath "$bin\camera-source.sha256" -Encoding ASCII -Value $digest
        cargo build --manifest-path $cameraManifest --locked --target $target --target-dir target --release --bin stools-camera-setup
        if ($LASTEXITCODE) { throw 'Virtual camera installer build failed' }
        if ($Test) {
            cargo test --manifest-path $cameraManifest --locked --target $target --target-dir target --release --bin stools-camera-setup
            if ($LASTEXITCODE) { throw 'Virtual camera installer tests failed' }
        }
    } finally { $env:STOOLS_CAMERA_DLL = $prevSource }
    $readers = @('modules/shared/DocumentReader.cs','modules/shared/OfficeReader.cs','modules/shared/ExplorerView.cs')
    $translationInputs = @('modules/shared/Portable.cs','/resource:modules/shared/components.tsv,sTools.Components.tsv',
        '/resource:modules/layout/offline/run.mjs,sTools.Bergamot.run.mjs',
        '/resource:modules/layout/offline/translator-worker.js,sTools.Bergamot.translator-worker.js',
        '/resource:modules/layout/offline/LICENSE-Bergamot,sTools.Bergamot.LICENSE-Bergamot')
    foreach ($file in Get-ChildItem modules\*.cs -Exclude Common.cs,layout.cs) {
        $id = $file.BaseName
        $sources = @('modules\Common.cs',$file.FullName)
        if ($id -in @('preview','convert')) { $sources += $readers }
        if ($id -in @('timer','pets','desktop','cat','cooling','wall','trace','convert')) { $sources += 'modules/shared/Portable.cs' }
        if ($id -in @('timer','pets','wall','cat','trace','cooling')) {
            $sources += @('/define:CLEAN_ARCHIVE','/resource:modules/shared/components.tsv,sTools.Components.tsv')
        }
        if ($id -eq 'tasks') { $sources += 'modules/tasks/Rules.cs' }
        if ($id -eq 'history') {
            $sources += @('/define:HISTORY_COMBINED','modules/tasks.cs','modules/tasks/Rules.cs','modules/trace.cs','modules/shared/Portable.cs')
            $sources += @(Get-ChildItem 'modules/trace/*.cs' | ForEach-Object { $_.FullName })
        }
        if ($id -in @('pets','timer','desktop','wall','cat')) { $sources += '/define:PRELOAD' }
        if ($id -eq 'camera') { $sources += '/define:CAMERA' }
        if ($id -eq 'trace') { $sources += '/define:STUTTOMETER_MODULE' }
        if ($id -eq 'cooling') { $sources += @('/define:COOLING') + @(Get-CoolingRuntime) }
        if ($id -eq 'voice') {
            $sources += @('/define:VOICE','modules/layout.cs')
            $sources += @(Get-ChildItem 'modules/layout/*.cs' | ForEach-Object { $_.FullName })
            $sources += $translationInputs
        }
        if ($id -in @('history','tasks')) { $sources += @('modules/tasks/MonitorWorkspace.cs','modules/tasks/ProcessControls.cs','modules/tasks/Services.cs','modules/tasks/StartupPrograms.cs','modules/tasks/OutboundRules.cs') }
        if ($id -in @('camera','capture')) { $sources += @('modules\capture\Document.cs','modules\capture\Editor.cs','modules\capture\ShotSink.cs') }
        if (($id -in @('camera','studio','convert','preview','cooling','cat','trace','home','voice','wall','layout','history','timer')) -and (Test-Path "modules/$id")) {
            $sources += @(Get-ChildItem "modules/$id/*.cs" | ForEach-Object { $_.FullName })
        }
        if ($id -in @('camera','studio')) { $sources += '/unsafe' }
        if ($id -in @('home','voice','tasks','history','cooling','trace','layout','timer','clicker')) { $sources += 'modules/camera/MediaUi.cs' }
        if ($id -eq 'camera') { $sources += @("/resource:$bin\stools-camera-setup.exe,sTools.CameraSetup.exe","/resource:$bin\camera-source.sha256,sTools.CameraSource.sha256") }
        if ($id -eq 'studio') { $sources += @("modules/camera/DirectShow.cs","modules/camera/Effects.cs","modules/camera/MediaUi.cs") }
        if ($id -eq 'timer') { $sources += @(Build-TaskTimerFork) }
        if ($id -eq 'weather') { $sources += @('/resource:assets/fonts/WeatherDigits.ttf,sTools.WeatherDigits.ttf','/resource:assets/fonts/OFL-Manrope.txt,sTools.WeatherDigits.OFL.txt') }
        Build-ManagedModule winexe "dist\packages\$id.exe" $sources
        if ($Test -and $id -in @('camera','studio')) {
            $entry = if ($id -eq "camera") { 'MediaCamera' } else { 'MediaStudio' }
            $testSources = $sources + @("/main:$entry", "tests/$entry.cs")
            Build-ManagedModule exe "target/$entry.exe" $testSources
            & "./target/$entry.exe"
            if ($LASTEXITCODE) { throw "$entry tests failed" }
        }
        if ($Test -and $id -eq 'camera') {
            foreach ($suite in @('Resolution','Portrait','Matte','Gesture','Workbench','BackgroundMotion','Pro','VirtualCamera','Resize','CameraShot')) {
                $testSources = $sources + @("/main:${suite}Tests", "tests/$suite.cs")
                Build-ManagedModule exe "target/${suite}Tests.exe" $testSources
                & "./target/${suite}Tests.exe"
                if ($LASTEXITCODE) { throw "$suite tests failed" }
            }
        }
        if ($Test -and $id -eq 'history') {
            $testSources = $sources + @('/main:ProcessWorkspaceTests','tests/ProcessWorkspace.cs')
            Build-ManagedModule exe 'target/ProcessWorkspaceTests.exe' $testSources
            & './target/ProcessWorkspaceTests.exe'
            if ($LASTEXITCODE) { throw 'ProcessWorkspace tests failed' }
        }
        if ($Test -and $id -eq 'radial') {
            $testSources = $sources + @('/main:RadialTests','tests/Radial.cs')
            Build-ManagedModule exe 'target/RadialTests.exe' $testSources
            & './target/RadialTests.exe'
            if ($LASTEXITCODE) { throw 'Radial menu tests failed' }
        }
        if ($Test -and $id -eq 'weather') {
            $testSources = $sources + @('/main:WeatherTests','tests/Weather.cs')
            Build-ManagedModule exe 'target/WeatherTests.exe' $testSources
            & './target/WeatherTests.exe'
            if ($LASTEXITCODE) { throw 'Weather tests failed' }
        }
        if ($Test -and $id -eq 'timer') {
            $testSources = $sources + @('/main:TimerTests','tests/Timer.cs')
            Build-ManagedModule exe 'target/TimerTests.exe' $testSources
            & './target/TimerTests.exe'
            if ($LASTEXITCODE) { throw 'Timer tests failed' }
        }
        if ($Test -and $id -eq 'cooling') {
            $testSources = $sources + @('/main:CoolingTest','/define:COOLING_TEST','tests/CoolingControl.cs','tests/OpenRgbLighting.cs')
            Build-ManagedModule exe 'target/CoolingControlTests.exe' $testSources
            & './target/CoolingControlTests.exe'
            if ($LASTEXITCODE) { throw 'CoolingControl tests failed' }
        }
        if ($Test -and $id -eq 'history') {
            $testSources = $sources + @('/main:ProcessWorkspaceTests','tests/ProcessWorkspace.cs')
            Build-ManagedModule exe 'target/ProcessWorkspace.exe' $testSources
            & './target/ProcessWorkspace.exe' --ui
            if ($LASTEXITCODE) { throw 'ProcessWorkspace tests failed' }
        }
        if ($Test -and $id -in @('home','voice','wall')) {
            $entry = if ($id -eq "voice") { 'VoiceTest' } else { 'Tool' }
            $testSources = $sources + @("/main:$entry", "/define:$($id.ToUpperInvariant())_TEST")
            Build-ManagedModule exe "target/$($id)Tests.exe" $testSources
            & "./target/$($id)Tests.exe"
            if ($LASTEXITCODE) { throw "$id tests failed" }
        }
        $ids += $id
    }
    New-Item -ItemType Directory -Force dist\compressed | Out-Null
    $sizes = foreach ($id in ($ids | Sort-Object)) {
        $path = "dist\compressed\$id.exe.gz"
        $src = [IO.File]::OpenRead((Resolve-Path "dist\packages\$id.exe").Path)
        try {
            $out = [IO.File]::Create((Join-Path $PWD $path))
            try {
                $gz = [IO.Compression.GZipStream]::new($out, [IO.Compression.CompressionLevel]::Optimal)
                try { $src.CopyTo($gz) } finally { $gz.Dispose() }
            } finally { $out.Dispose() }
        } finally { $src.Dispose() }
        "$id $((Get-Item $path).Length)"
    }
    Set-Content -Path packages.sizes -Value $sizes -Encoding Ascii
    $manifest = foreach ($id in ($ids | Sort-Object)) {
        $hash = (Get-FileHash "dist\packages\$id.exe" -Algorithm SHA256).Hash.ToLowerInvariant()
        "$hash  $id.exe"
    }
    Set-Content -Path packages.sha256 -Value $manifest -Encoding Ascii
    $componentIndex = @{}
    foreach ($line in Get-Content 'modules/shared/components.tsv') {
        $fields = $line -split "`t"
        $componentIndex[$fields[3]] = $fields
    }
    foreach ($line in Get-Content 'assets/bundled-components.tsv') {
        $path, $url = $line -split "`t",2
        $entry = $componentIndex[$path]
        if ($null -eq $entry) { throw "Missing catalogue entry for $path" }
        $destination = Join-Path (Resolve-Path 'dist/compressed').Path $path
        New-Item -ItemType Directory -Force (Split-Path -Parent $destination) | Out-Null
        if ((Test-Path -LiteralPath $destination) -and (Get-FileHash -LiteralPath $destination).Hash -eq $entry[5]) { continue }
        $temporary = "$destination.part"
        try {
            curl.exe -q --fail --location --proto '=https' --proto-redir '=https' --max-time 60 --max-filesize $entry[4] $url -o $temporary
            if ($LASTEXITCODE -or (Get-FileHash -LiteralPath $temporary).Hash -ne $entry[5]) { throw "Invalid bundled component $path" }
            Move-Item -LiteralPath $temporary -Destination $destination -Force
        } finally { Remove-Item -LiteralPath $temporary -ErrorAction SilentlyContinue }
    }
    $previousCatalogManifest = $env:STOOLS_CATALOG_MANIFEST_DIR
    $previousBundleDirectory = $env:STOOLS_BUNDLED_DIR
    try {
        $env:STOOLS_BUNDLED_DIR = (Resolve-Path 'dist/compressed').Path
        if ($Release) { Remove-Item Env:STOOLS_CATALOG_MANIFEST_DIR -ErrorAction SilentlyContinue }
        else { $env:STOOLS_CATALOG_MANIFEST_DIR = $PSScriptRoot }
        cargo build --locked --target $target --target-dir target --release --bin hub
        if ($LASTEXITCODE) { throw 'sTools build failed' }
    } finally {
        $env:STOOLS_CATALOG_MANIFEST_DIR = $previousCatalogManifest
        $env:STOOLS_BUNDLED_DIR = $previousBundleDirectory
    }
    Copy-Item "$bin\hub.exe" dist\sTools.exe
    Copy-Item packages.sha256 dist\packages.sha256
    $archives = foreach ($id in ($ids | Sort-Object)) {
        $digest = (Get-FileHash "dist\compressed\$id.exe.gz" -Algorithm SHA256).Hash.ToLowerInvariant()
        "$digest  $id.exe.gz"
    }
    Set-Content -LiteralPath 'dist\compressed.sha256' -Encoding Ascii -Value $archives
    $hubHash = (Get-FileHash 'dist\sTools.exe' -Algorithm SHA256).Hash.ToLowerInvariant()
    Set-Content -LiteralPath 'dist\SHA256SUMS' -Encoding Ascii -Value (@("$hubHash  sTools.exe") + $archives)
    if ($Test) {
        try {
            $env:STOOLS_CATALOG_MANIFEST_DIR = $PSScriptRoot
            cargo test --locked --target $target --target-dir target --release
            if ($LASTEXITCODE) { throw 'Native checks failed' }
        } finally { $env:STOOLS_CATALOG_MANIFEST_DIR = $previousCatalogManifest }
        cargo test --manifest-path $cameraManifest --locked --target $target --target-dir target --release --lib
        if ($LASTEXITCODE) { throw 'Virtual camera tests failed' }
        Build-ManagedModule exe 'target/WindowChromeTests.exe' @('/main:WindowChromeTests','tests/WindowChrome.cs','modules/Common.cs')
        & ./target/WindowChromeTests.exe
        if ($LASTEXITCODE) { throw 'Window chrome tests failed' }
        Build-ManagedModule exe 'target/CameraIdentityTests.exe' @('/main:CameraIdentityTests','tests/CameraIdentity.cs','modules/camera/CameraIdentity.cs')
        & ./target/CameraIdentityTests.exe
        if ($LASTEXITCODE) { throw 'Camera identity tests failed' }
        Build-ManagedModule exe 'target/SphynxTests.exe' @('/main:SphynxTests','tests/Sphynx.cs','modules/Common.cs','modules/shared/Portable.cs','modules/cat.cs')
        & ./target/SphynxTests.exe
        if ($LASTEXITCODE) { throw 'Sphynx original package tests failed' }
        Build-ManagedModule exe 'target/MonitoringTests.exe' @('tests/Monitoring.cs')
        & ./target/MonitoringTests.exe (Resolve-Path 'dist/packages').Path
        if ($LASTEXITCODE) { throw 'Monitoring tests failed' }
        $traceTests = @('/main:TraceTests','tests/Trace.cs','modules/Common.cs','modules/shared/Portable.cs','modules/camera/MediaUi.cs','modules/trace.cs')
        $traceTests += @(Get-ChildItem 'modules/trace/*.cs' | ForEach-Object { $_.FullName })
        Build-ManagedModule exe 'target/TraceTests.exe' $traceTests
        & ./target/TraceTests.exe
        if ($LASTEXITCODE) { throw 'Trace checks failed' }
        $convertTests = @('/main:ConvertTests','tests/Convert.cs','modules/Common.cs','modules/shared/Portable.cs','modules/convert.cs')
        $convertTests += $readers
        $convertTests += @(Get-ChildItem 'modules/convert/*.cs' | ForEach-Object { $_.FullName })
        Build-ManagedModule exe 'target/ConvertTests.exe' $convertTests
        & ./target/ConvertTests.exe
        if ($LASTEXITCODE) { throw 'Convert checks failed' }
        $assistantTests = @('/main:AssistantTests','tests/Assistant.cs','modules/Common.cs','modules/layout.cs','modules/camera/MediaUi.cs')
        $assistantTests += @(Get-ChildItem 'modules/layout/*.cs' | ForEach-Object { $_.FullName })
        $assistantTests += $translationInputs
        Build-ManagedModule exe 'target/AssistantTests.exe' $assistantTests
        & ./target/AssistantTests.exe
        if ($LASTEXITCODE) { throw 'Assistant checks failed' }
        $previewTests = @('/define:PREVIEW','/main:PreviewTests','tests/Preview.cs','modules/Common.cs','modules/preview.cs')
        $previewTests += $readers
        $previewTests += @(Get-ChildItem 'modules/preview/*.cs' | ForEach-Object { $_.FullName })
        Build-ManagedModule exe 'target/PreviewTests.exe' $previewTests
        & ./target/PreviewTests.exe
        if ($LASTEXITCODE) { throw 'Preview checks failed' }
        Build-ManagedModule exe 'target/PortableTests.exe' @('tests/Portable.cs','modules/shared/Portable.cs')
        & ./target/PortableTests.exe
        if ($LASTEXITCODE) { throw 'Portable checks failed' }
        Build-ManagedModule exe 'target\Checks.exe' @('tests\Modules.cs')
        & .\target\Checks.exe
        if ($LASTEXITCODE) { throw 'Managed checks failed' }
        Build-ManagedModule exe 'target\CaptureChecks.exe' @('tests\Capture.cs','modules\capture\Document.cs','modules\capture\Editor.cs')
        & .\target\CaptureChecks.exe
        if ($LASTEXITCODE) { throw 'Capture checks failed' }
        Build-ManagedModule exe 'target/CameraRegression.exe' @('tests/CameraRegression.cs','modules/studio/Movie.cs','modules/studio/Edition.cs','modules/studio/Mp4.cs','modules/camera/Effects.cs')
        & ./target/CameraRegression.exe
        if ($LASTEXITCODE) { throw 'Camera regression failed' }
        Build-ManagedModule exe 'target/StudioTests.exe' @('tests/Studio.cs','modules/studio/Movie.cs','modules/studio/Edition.cs','modules/studio/Mp4.cs','modules/camera/Effects.cs')
        & ./target/StudioTests.exe
        if ($LASTEXITCODE) { throw 'Studio checks failed' }
        Build-ManagedModule exe 'target/Shortcuts.exe' @('tests/Shortcuts.cs')
        & ./target/Shortcuts.exe 'dist/packages/voice.exe'
        if ($LASTEXITCODE) { throw 'Shortcut checks failed' }
        Build-ManagedModule exe 'target/ClickTests.exe' @('/main:ClickTests','tests/Clicks.cs','modules/Common.cs','modules/clicker.cs','modules/camera/MediaUi.cs')
        & ./target/ClickTests.exe
        if ($LASTEXITCODE) { throw 'Click checks failed' }
    }
} finally {
    Pop-Location
}
