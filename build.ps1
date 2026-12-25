$ErrorActionPreference = 'Stop'
Push-Location -LiteralPath $PSScriptRoot
try {
    $compiler = dotnet --list-sdks | ForEach-Object {
        if ($_ -match '^(\S+) \[(.+)\]$') {
            Join-Path $Matches[2] "$($Matches[1])\Roslyn\bincore\csc.dll"
        }
    } | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -Last 1
    if (!$compiler) { throw 'Install the .NET SDK (x64) first.' }
    $fx = "$env:windir\Microsoft.NET\Framework64\v4.0.30319"
    $refs = @(
        'mscorlib','Microsoft.CSharp','System','System.Core','System.Drawing',
        'System.Windows.Forms','System.Management','System.Web.Extensions','System.Xml',
        'System.Xaml','WPF\WindowsBase','WPF\PresentationCore','WPF\PresentationFramework',
        'WPF\UIAutomationClient','WPF\UIAutomationTypes'
    ) | ForEach-Object { "/r:$fx\$_.dll" }
    $sources = @(
        'Launcher.cs','BrowserLogin.cs','Profiles.cs','Face.cs','Wheel.cs','Options.cs','RunningTasks.cs',
        'WindowFocus.cs','Regression.cs','MemoryCare.cs','ProfileExit.cs',
        'Relay.cs','RelayFocus.cs','RelayWindow.cs','AutoRelay.cs','RelayAccount.cs',
        'RelayModel.cs','RelayChannel.cs','RelayDiscovery.cs','RelayInteraction.cs','RelayWorker.cs'
    )
    $flags = @(
        '/nologo','/noconfig','/nostdlib+','/optimize+','/debug-','/deterministic+',
        '/codepage:65001','/platform:x64','/resource:Relay.xaml,Relay.xaml','/win32icon:wheel.ico'
    )
    foreach ($id in @('Default') + (1..18 | ForEach-Object { $_.ToString('D2') })) {
        $flags += "/resource:avatars\$id.ico,avatars.$id.ico"
    }
    $work = Join-Path ([IO.Path]::GetTempPath()) ('GPTWheel-' + [guid]::NewGuid().ToString('N'))
    $bundle = Join-Path $work 'GPTWheel'
    [void][IO.Directory]::CreateDirectory($bundle)
    & dotnet $compiler @flags @refs /target:exe "/out:$work\Check.exe" @sources 'tests\ExitChecks.cs' 'tests\RelayChecks.cs'
    if ($LASTEXITCODE) { throw 'Check build failed' }
    & "$work\Check.exe" --check
    if ($LASTEXITCODE) { throw 'Regression checks failed' }
    $exe = Join-Path $bundle 'GPTWheel.exe'
    & dotnet $compiler @flags @refs /target:winexe "/out:$exe" @sources
    if ($LASTEXITCODE) { throw 'Release build failed' }
    Copy-Item -LiteralPath '使用说明.txt' -Destination $bundle
    $check = Start-Process -FilePath $exe -ArgumentList '--check' -WorkingDirectory $bundle -WindowStyle Hidden -PassThru
    if (!$check.WaitForExit(30000) -or $check.ExitCode -ne 0) { throw 'Release checks failed' }
    if (Compare-Object @('GPTWheel.exe','使用说明.txt') (Get-ChildItem -LiteralPath $bundle -Force).Name) {
        throw 'Unexpected bundle content'
    }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = Join-Path $work 'GPTWheel-Windows-x64.zip'
    [IO.Compression.ZipFile]::CreateFromDirectory($bundle,$zip,[IO.Compression.CompressionLevel]::Optimal,$true,[Text.Encoding]::UTF8)
    [void][IO.Directory]::CreateDirectory("$PSScriptRoot\dist")
    Copy-Item -LiteralPath $zip -Destination "$PSScriptRoot\dist" -Force
    Get-FileHash -LiteralPath '.\dist\GPTWheel-Windows-x64.zip' | Format-List Path,Hash
    foreach ($file in @($zip,$exe,"$bundle\使用说明.txt","$work\Check.exe",$bundle,$work)) {
        Remove-Item -LiteralPath $file -ErrorAction Stop
    }
} finally {
    Pop-Location
}
