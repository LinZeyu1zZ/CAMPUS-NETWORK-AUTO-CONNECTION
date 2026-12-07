param([switch]$Test, [switch]$Stage, [switch]$ProbePortal)

$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
if (-not (Test-Path -LiteralPath $compiler)) {
    throw 'The 64-bit .NET Framework 4.x C# compiler is required.'
}

$output = Join-Path $PSScriptRoot $(if ($Stage) { 'CAMPUS NETWORK AUTO CONNECTION.next.exe' } else { 'CAMPUS NETWORK AUTO CONNECTION.exe' })
$hotspot = Join-Path $PSScriptRoot 'hotspot.ps1'
$sources = @('Program.cs', 'Monitor.cs', 'WindowsServices.cs', 'WifiProfiles.cs', 'Drcom.cs', 'ScriptLogin.cs') | ForEach-Object {
    Join-Path $PSScriptRoot $_
}
$arguments = @('/nologo', '/platform:x64', '/codepage:65001', '/optimize+', '/warnaserror+',
    '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll', '/r:System.Net.Http.dll', '/r:System.Web.Extensions.dll',
    '/r:Microsoft.CSharp.dll', '/r:System.Security.dll', '/r:System.Web.dll', "/resource:$hotspot,CampusNetwork.Hotspot",
    "/resource:$(Join-Path $PSScriptRoot 'CampusNetwork.Login.ps1'),CampusNetwork.Login")
if ($Test -or $ProbePortal) {
    if ($Test) {
        $previousModulePath = $env:PSModulePath
        try {
            Remove-Item Env:\PSModulePath -ErrorAction SilentlyContinue
            & (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe') -NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File (Join-Path $PSScriptRoot 'CampusNetwork.Script.Tests.ps1')
            if ($LASTEXITCODE -ne 0) { throw 'PowerShell regression tests failed.' }
        } finally { $env:PSModulePath = $previousModulePath }
    }
    $testOutput = Join-Path ([IO.Path]::GetTempPath()) ('CampusNetwork.Tests-' + [guid]::NewGuid().ToString('N') + '.exe')
    try {
        & $compiler @arguments /target:exe /main:CampusNetwork.MonitorTests "/out:$testOutput" @sources (Join-Path $PSScriptRoot 'Monitor.Tests.cs')
        if ($LASTEXITCODE -ne 0) { throw "Compiler exited with code $LASTEXITCODE." }
        if ($ProbePortal) { & $testOutput --probe-portal }
        else { & $testOutput }
        if ($LASTEXITCODE -ne 0) { throw "Tests exited with code $LASTEXITCODE." }
    }
    finally { if (Test-Path -LiteralPath $testOutput) { Remove-Item -LiteralPath $testOutput } }
}
else {
    & $compiler @arguments /target:winexe "/out:$output" @sources
    if ($LASTEXITCODE -ne 0) { throw "Compiler exited with code $LASTEXITCODE." }
    Get-Item -LiteralPath $output
}
