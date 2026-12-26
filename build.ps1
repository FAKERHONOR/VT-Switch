param([switch]$Test)
$ErrorActionPreference = 'Stop'
Push-Location -LiteralPath $PSScriptRoot
try {
    $fx = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319'
    $compiler = Join-Path $fx 'csc.exe'
    $parameters = @(
        '/nologo','/platform:x64','/optimize+','/codepage:65001','/warn:4','/warnaserror+',
        '/r:System.Management.dll','/r:System.Xaml.dll',
        "/r:$fx\WPF\WindowsBase.dll","/r:$fx\WPF\PresentationCore.dll","/r:$fx\WPF\PresentationFramework.dll",
        '/resource:src\Main.xaml,Main.xaml','/resource:src\Confirm.xaml,Confirm.xaml',
        '/win32icon:src\switch.ico','src\Engine.cs','src\App.cs'
    )
    $name = (-join ([char[]](0x865A,0x62DF,0x5316,0x5207,0x6362,0x5668))) + '.exe'
    & $compiler '/target:winexe' '/win32manifest:src\app.manifest' "/out:$name" @parameters
    if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
    Get-Item -LiteralPath $name | Select-Object FullName, Length
    if ($Test) {
        & $compiler '/target:exe' '/main:VtSwitch.Tests' '/out:tests\Checks.exe' @parameters 'tests\Checks.cs'
        if ($LASTEXITCODE -ne 0) { throw 'Test build failed' }
        & '.\tests\Checks.exe'
        if ($LASTEXITCODE -ne 0) { throw 'Tests failed' }
    }
} finally { Pop-Location }
