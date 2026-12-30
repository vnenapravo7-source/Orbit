# PowerShell 7 x64 or Windows PowerShell 5.1 x64. Run from a checkout matching the installed version.
# Creates a temporary, current-user test camera with a random name. Does not
# open the webcam, change its driver or install any COM components.
# Example: .\tests\Test-VirtualCamera.ps1 -CameraExe "$env:LOCALAPPDATA\sTools\v0.5.11\camera.exe"
[CmdletBinding(DefaultParameterSetName='Device')]
param(
    [Parameter(Mandatory=$true,ParameterSetName='Device')][string]$CameraExe,
    [Parameter(Mandatory=$true,ParameterSetName='Self')][switch]$SelfTest
)
$ErrorActionPreference = 'Stop'
# Avoid including local file names, stack traces or the user's command line in reports.
trap { Write-Output 'launcher=failed'; exit 1 }
if (-not [Environment]::Is64BitProcess -or $env:PROCESSOR_ARCHITECTURE -ne 'AMD64') {
    Write-Output 'launcher=requires-x64'; exit 1
}
$compiler = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$source = Join-Path $PSScriptRoot 'NativeCameraCheck.cs'
if ($SelfTest) { $arg = '--self-test' }
else {
    if (-not [IO.Path]::IsPathRooted($CameraExe) -or [IO.Path]::GetFileName($CameraExe) -ne 'camera.exe' -or
        $CameraExe -notmatch '^[A-Za-z]:\\' -or -not [IO.File]::Exists($CameraExe)) {
        Write-Output 'launcher=missing-local-camera-exe'; exit 1
    }
    $arg = [IO.Path]::GetFullPath($CameraExe)
    $manifest = Join-Path (Split-Path -Parent $PSScriptRoot) 'packages.sha256'
    $expected = @(Get-Content -LiteralPath $manifest | Where-Object { $_ -match '^[0-9a-f]{64}\s+camera\.exe$' })
    if ($expected.Count -ne 1) { Write-Output 'launcher=manifest-error'; exit 1 }
    $digest = $expected[0].Substring(0,64)
}
$dir = Join-Path ([IO.Path]::GetTempPath()) ('sToolsMf-' + [Guid]::NewGuid().ToString('N'))
$proc = $null
try {
    [void][IO.Directory]::CreateDirectory($dir)
    $exe = Join-Path $dir 'NativeCameraCheck.exe'
    & $compiler /nologo /noconfig /target:exe /platform:x64 /optimize+ /r:System.dll /r:System.Core.dll "/out:$exe" $source *> $null
    if ($LASTEXITCODE -ne 0) { Write-Output 'launcher=compile-failed'; exit 1 }
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $exe
    $psi.Arguments = '"' + $arg + '"'
    if (-not $SelfTest) { $psi.Arguments += ' ' + $digest }
    $psi.WorkingDirectory = $dir
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.CreateNoWindow = $true
    $proc = [Diagnostics.Process]::Start($psi)
    $outTask = $proc.StandardOutput.ReadToEndAsync()
    $errTask = $proc.StandardError.ReadToEndAsync()
    if (-not $proc.WaitForExit(60000)) {
        # Only the test process. Session-lifetime cameras expire on process exit.
        $proc.Kill()
        [void]$proc.WaitForExit(5000)
        if ($outTask.Wait(1000)) { Write-Output ($outTask.Result.TrimEnd()) }
        Write-Output 'launcher=timeout cleanup=unverified'; exit 1
    }
    Write-Output ($outTask.Result.TrimEnd())
    if ($proc.ExitCode -ne 0) { exit 1 }
} finally {
    if ($proc) { $proc.Dispose() }
    if ([IO.File]::Exists($exe)) { [IO.File]::Delete($exe) }
    if ([IO.Directory]::Exists($dir)) { [IO.Directory]::Delete($dir) }
}
