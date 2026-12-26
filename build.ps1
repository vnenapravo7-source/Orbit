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
        & $compiler /nologo /noconfig /nostdlib /codepage:65001 /optimize+ /platform:x64 "/target:$kind" "/out:$outFile" @refs @sources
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
        Build-ManagedModule winexe "dist\packages\$id.exe" @('modules\Common.cs',$file.FullName)
        $ids += $id
    }
    $manifest = foreach ($id in ($ids | Sort-Object)) {
        $hash = (Get-FileHash "dist\packages\$id.exe" -Algorithm SHA256).Hash.ToLowerInvariant()
        "$hash  $id.exe"
    }
    Set-Content -Path packages.sha256 -Value $manifest -Encoding Ascii
    cargo build --locked --target $target --target-dir target --release --bin hub
    if ($LASTEXITCODE) { throw 'Orbit build failed' }
    Copy-Item "$bin\hub.exe" dist\Orbit.exe
    if ($Test) {
        cargo test --locked --target $target --target-dir target --release
        if ($LASTEXITCODE) { throw 'Native checks failed' }
        Build-ManagedModule exe 'target\Checks.exe' @('tests\Modules.cs')
        & .\target\Checks.exe
        if ($LASTEXITCODE) { throw 'Managed checks failed' }
    }
} finally {
    Pop-Location
}
