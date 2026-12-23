# Builds Buoaaa and runs its offline tests, the groups side by side.
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'; $env:DOTNET_NOLOGO = '1'
$dotnet = 'C:\Program Files\dotnet\dotnet.exe'
& $dotnet build "$PSScriptRoot\Buoaaa.Tests\Buoaaa.Tests.csproj" -v q -clp:NoSummary | ForEach-Object { $_.Replace("$PSScriptRoot\", '') } | Where-Object { $_ -match 'error|warning|FAILED' -and $_ -notmatch '^\s+0 ' } | Select-Object -Unique -First 30
if ($LASTEXITCODE -ne 0) { exit 1 }

$exe = "$PSScriptRoot\Buoaaa.Tests\bin\Debug\net10.0-windows10.0.19041.0\Buoaaa.Tests.exe"
$runs = foreach ($group in 'core data', 'speech', 'wake', 'chat', 'live') {
    $out = Join-Path $env:TEMP "buoaaa-$($group.Replace(' ', '')).txt"
    $process = Start-Process $exe -ArgumentList $group -NoNewWindow -PassThru -RedirectStandardOutput $out
    $null = $process.Handle # taken at once, or the exit code is lost
    [pscustomobject]@{ Out = $out; Process = $process }
}
$bad = 0
foreach ($run in $runs) {
    if (-not $run.Process.WaitForExit(80000)) { $run.Process.Kill(); 'A test group took too long.' }
    if ($run.Process.ExitCode -ne 0) { $bad++ }
    [IO.File]::ReadAllText($run.Out); Remove-Item $run.Out
}
if ($bad) { "$bad test group(s) failed"; exit 1 }
'All test groups passed'
