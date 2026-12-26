param([switch]$Test)
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    $framework = Join-Path ${env:ProgramFiles(x86)} 'Reference Assemblies\Microsoft\Framework\.NETFramework\v4.8'
    $compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    $refs = foreach ($name in @('mscorlib','System','System.Core','System.Windows.Forms','System.Drawing',
            'Microsoft.CSharp','System.Management','System.Web.Extensions','System.Security','System.Xaml',
            'System.Speech','PresentationCore','WindowsBase','UIAutomationClient','UIAutomationTypes')) {
        $path = Join-Path $framework "$name.dll"
        if (!(Test-Path $path)) { $path = Join-Path $framework "WPF\$name.dll" }
        if (!(Test-Path $path)) { throw "Install .NET Framework 4.8 Developer Pack. Missing $name.dll" }
        "/reference:$path"
    }
    function Build-ManagedModule($kind, $outFile, $sources) {
        $defines = if ($outFile -like "*preview.exe") { "/define:PREVIEW" } else { "/define:ORBIT" }
        & $compiler /nologo /noconfig $defines /nostdlib /codepage:65001 /optimize+ /platform:x64 "/target:$kind" "/out:$outFile" @refs @sources
        if ($LASTEXITCODE) { throw "Compilation failed for $outFile" }
    }
    New-Item -ItemType Directory -Force dist\packages | Out-Null
    $ids = @('audio','battery','brightness')
    $target = 'x86_64-pc-windows-msvc'
    $bin = "target\$target\release"
    cargo build --locked --target $target --target-dir target --release --bin audio --bin battery --bin brightness
    if ($LASTEXITCODE) { throw 'Native module build failed' }
    foreach ($id in $ids) { Copy-Item "$bin\$id.exe" dist\packages }
    foreach ($file in Get-ChildItem modules\*.cs -Exclude Common.cs) {
        $id = $file.BaseName
        $sources = @('modules\Common.cs',$file.FullName)
        if ($id -eq 'capture') { $sources += @('modules\capture\Document.cs','modules\capture\Editor.cs') }
        Build-ManagedModule winexe "dist\packages\$id.exe" $sources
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
    cargo build --locked --target $target --target-dir target --release --bin hub
    if ($LASTEXITCODE) { throw 'Orbit build failed' }
    Copy-Item "$bin\hub.exe" dist\sTools.exe
    cargo build --locked --target $target --target-dir target --release --features offline --bin hub
    if ($LASTEXITCODE) { throw 'Offline build failed' }
    Copy-Item "$bin\hub.exe" dist\sTools-Full.exe
    if ($Test) {
        cargo test --locked --features offline --target $target --target-dir target --release
        if ($LASTEXITCODE) { throw 'Native checks failed' }
        Build-ManagedModule exe 'target\Checks.exe' @('tests\Modules.cs')
        & .\target\Checks.exe
        if ($LASTEXITCODE) { throw 'Managed checks failed' }
        Build-ManagedModule exe 'target\CaptureChecks.exe' @('tests\Capture.cs','modules\capture\Document.cs','modules\capture\Editor.cs')
        & .\target\CaptureChecks.exe
        if ($LASTEXITCODE) { throw 'Capture checks failed' }
    }
} finally {
    Pop-Location
}
