$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$cli = Join-Path $PSScriptRoot 'out/cli/trackpadctl.exe'
$native = Join-Path $PSScriptRoot 'out/native-ninja'
$fixtures = Join-Path $PSScriptRoot 'fixtures'

ctest --test-dir $native --output-on-failure
if ($LASTEXITCODE -ne 0) { throw 'Native tests failed.' }

foreach ($case in 'usb-baseline', 'bluetooth-scroll', 'usb-drag') {
    $arguments = @('replay', 'run', '--file', (Join-Path $fixtures "$case.ndjson"))
    $profile = Join-Path $fixtures "$case.profile.json"
    if (Test-Path -LiteralPath $profile) { $arguments += @('--profile', $profile) }
    $expected = (Get-Content -LiteralPath (Join-Path $fixtures "$case.expected.ndjson")) -join "`n"
    foreach ($run in 1, 2) {
        $actual = (& $cli @arguments) -join "`n"
        if ($LASTEXITCODE -ne 0 -or $actual -cne $expected) {
            throw "Fixture $case failed on run $run.`nExpected:`n$expected`nActual:`n$actual"
        }
    }
    Write-Output "Verified $case twice."
}

$scratch = Join-Path $PSScriptRoot ("out/check-" + [Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $scratch
$profile = Join-Path $scratch 'default.json'
$events = Join-Path $scratch 'events.ndjson'
$report = Join-Path $scratch 'report.json'
$broken = Join-Path $scratch 'broken.ndjson'
try {
    & $cli profile defaults --output $profile
    if ($LASTEXITCODE -ne 0) { throw 'Could not create the default profile.' }
    $sample = Join-Path $fixtures 'usb-baseline.ndjson'
    & $cli replay run --file $sample --profile $profile --output $events
    if ($LASTEXITCODE -ne 0) { throw 'Could not replay with file output.' }
    $expected = (Get-Content -LiteralPath (Join-Path $fixtures 'usb-baseline.expected.ndjson')) -join "`n"
    if (((Get-Content -LiteralPath $events) -join "`n") -cne $expected) {
        throw 'File replay differs from the golden fixture.'
    }
    $before = Get-FileHash -LiteralPath $events
    $null = & $cli replay run --file $sample --output $events 2>&1
    if ($LASTEXITCODE -eq 0 -or (Get-FileHash -LiteralPath $events).Hash -ne $before.Hash) {
        throw 'Replay overwrote an existing output file.'
    }

    $sampleLines = Get-Content -LiteralPath $sample
    $badCases = @(
        @{ Line = '{"ms":11,"report":"0200"}'; Error = 'Unexpected report ID, report length, or duplicate contact ID' }
        @{ Line = '{"ms":9,"event":"tick"}'; Error = 'Event timestamps must be nondecreasing' }
    )
    foreach ($bad in $badCases) {
        [IO.File]::WriteAllLines($broken, @($sampleLines[0], $sampleLines[1], $sampleLines[2], $bad.Line))
        $message = (& $cli replay run --file $broken --output ($broken + '.output') 2>&1) -join "`n"
        if ($LASTEXITCODE -eq 0 -or $message -notmatch [regex]::Escape("Trace line 4: $($bad.Error)") -or
            (Test-Path -LiteralPath ($broken + '.output'))) {
            throw "Invalid replay did not fail atomically. $message"
        }
    }

    $devices = (& $cli devices list --json) -join "`n"
    if ($LASTEXITCODE -ne 0 -or -not $devices.StartsWith('[')) { throw 'Device listing failed.' }
    & $cli diagnostics collect --output $report
    if ($LASTEXITCODE -ne 0) { throw 'Diagnostics collection failed.' }
    $diagnostics = Get-Content -LiteralPath $report -Raw | ConvertFrom-Json
    if ($diagnostics.schemaVersion -ne 1 -or $diagnostics.driver.operatingMode -ne 'offline-replay') {
        throw 'Unexpected diagnostic report.'
    }
    $null = & $cli config show --device 'HID\UNRELATED' 2>&1
    if ($LASTEXITCODE -eq 0) { throw 'Configuration accepted an unrelated device ID.' }
    foreach ($operation in 'install', 'uninstall') {
        $message = (& $cli driver $operation 2>&1) -join "`n"
        if ($LASTEXITCODE -eq 0 -or $message -notmatch 'unavailable') {
            throw "Unexpected driver command response. $message"
        }
    }
    Write-Output 'Verified file output, malformed traces, device listing, and diagnostics.'
}
finally {
    foreach ($file in $profile, $events, $report, $broken, ($broken + '.output')) {
        if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file }
    }
    Remove-Item -LiteralPath $scratch
}
