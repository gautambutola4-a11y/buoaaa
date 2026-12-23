# Makes release\Buoaaa-Setup.exe and the zip to share. Needs the .NET 10 SDK.
# Run test.ps1 first; this script only builds.
$ErrorActionPreference = 'Stop'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'; $env:DOTNET_NOLOGO = '1'
$version = '0.9.0'
$obj = "$PSScriptRoot\obj\setup"; $app = "$obj\app"; $rel = "$PSScriptRoot\release"
if (Test-Path $app) { Remove-Item $app -Recurse -Force }
New-Item -ItemType Directory -Force $app, $rel | Out-Null

# The app with .NET inside it, so others need nothing else. No debug files: they hold folder names of the PC it was built on.
& 'C:\Program Files\dotnet\dotnet.exe' publish "$PSScriptRoot\Buoaaa.App\Buoaaa.App.csproj" -c Release -r win-x64 --self-contained true -o $app -v q -clp:NoSummary "-p:Version=$version" -p:DebugType=none -p:DebugSymbols=false "-p:PathMap=$PSScriptRoot=/buoaaa"
if ($LASTEXITCODE) { throw 'Publishing failed.' }

# The installer uses the compiler that ships with Windows, so it runs on any PC and stays small.
$fw = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"; $ico = "$PSScriptRoot\Buoaaa.App\Resources\buoaaa.ico"
$common = @('/nologo', '/optimize+', '/platform:x64', '/target:winexe', '/codepage:65001', "/win32icon:$ico", "/win32manifest:$PSScriptRoot\Buoaaa.App\app.manifest", "/resource:$ico,icon") +
    ('PresentationCore', 'PresentationFramework', 'WindowsBase' | ForEach-Object { "/r:$fw\WPF\$_.dll" }) +
    ('System.Xaml', 'System.Core', 'System.IO.Compression', 'System.IO.Compression.FileSystem', 'Microsoft.CSharp' | ForEach-Object { "/r:$fw\$_.dll" })
$src = "$PSScriptRoot\Buoaaa.Setup\Setup.cs"
& "$fw\csc.exe" @common "/out:$app\Uninstall.exe" $src; if ($LASTEXITCODE) { throw 'Building the uninstaller failed.' }

Add-Type -AssemblyName System.IO.Compression.FileSystem
$payload = "$obj\app.zip"; if (Test-Path $payload) { Remove-Item $payload }
[IO.Compression.ZipFile]::CreateFromDirectory($app, $payload, 'Optimal', $false)
& "$fw\csc.exe" @common "/resource:$payload,app" "/out:$rel\Buoaaa-Setup.exe" $src; if ($LASTEXITCODE) { throw 'Building the installer failed.' }

$share = "$obj\share"; if (Test-Path $share) { Remove-Item $share -Recurse -Force }
New-Item -ItemType Directory $share | Out-Null
Copy-Item "$rel\Buoaaa-Setup.exe", "$PSScriptRoot\Buoaaa.Setup\Read me first.txt" $share
$zip = "$rel\Buoaaa-$version.zip"; if (Test-Path $zip) { Remove-Item $zip }
[IO.Compression.ZipFile]::CreateFromDirectory($share, $zip, 'Optimal', $false)
'{0}: {1:N0} MB, installed {2:N0} MB' -f $zip, ((Get-Item $zip).Length / 1MB), ((Get-ChildItem $app -Recurse -File | Measure-Object Length -Sum).Sum / 1MB)
