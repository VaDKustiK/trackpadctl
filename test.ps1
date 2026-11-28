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
$capture = Join-Path $scratch 'capture.ndjson'
$extracted = Join-Path $scratch 'extracted.ndjson'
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

    $captureHeader = '{"schemaVersion":1,"kind":"trackpadctl-capture","model":"Lightning","transport":"bluetooth","timeUnit":"us"}'
    $mouseSource = '{"kind":"collection","us":0,"source":1,"deviceType":"mouse","usagePage":1}'
    $hidSource = '{"kind":"collection","us":0,"source":2,"deviceType":"hid","usagePage":65280}'
    $digitizer = '{"kind":"collection","us":0,"source":3,"deviceType":"hid","usagePage":13}'
    $mouse = '{"kind":"mouse","us":100,"source":1,"x":0,"y":1,"buttonFlags":1024,"vertical":-8}'
    $digitizerEvent = '{"kind":"hid","us":200,"source":3,"report":"31000000"}'
    $nonApple = '{"kind":"hid","us":300,"source":2,"report":"44000000"}'
    $summary = '{"kind":"summary","us":90000}'
    $bluetooth = Get-Content -LiteralPath (Join-Path $fixtures 'bluetooth-scroll.ndjson')
    $entries = foreach ($line in $bluetooth[1..($bluetooth.Length - 1)]) {
        $inputEvent = $line | ConvertFrom-Json
        @{ kind = 'hid'; us = [long]$inputEvent.ms * 1000 + 500; source = 2; report = $inputEvent.report } |
            ConvertTo-Json -Compress
    }
    $prefix = @($captureHeader, $mouseSource, $hidSource, $digitizer)
    $body = @($mouse, $digitizerEvent, $nonApple) + $entries
    [IO.File]::WriteAllLines($capture, [string[]]($prefix + $body + $summary))
    $null = & $cli capture extract --file $capture --output $extracted
    if ($LASTEXITCODE -ne 0) { throw 'Could not extract the synthetic Bluetooth capture.' }
    $expected = (Get-Content -LiteralPath (Join-Path $fixtures 'bluetooth-scroll.expected.ndjson')) -join "`n"
    $actual = (& $cli replay run --file $extracted --profile (Join-Path $fixtures 'bluetooth-scroll.profile.json')) -join "`n"
    if ($LASTEXITCODE -ne 0 -or $expected -cne $actual) { throw 'Extracted data did not replay as expected.' }
    Remove-Item -LiteralPath $extracted

    [IO.File]::WriteAllLines($capture, [string[]]($prefix + @($mouse, $digitizerEvent, $nonApple, $summary)))
    $message = (& $cli capture extract --file $capture --output $extracted 2>&1) -join "`n"
    if ($LASTEXITCODE -eq 0 -or $message -notmatch 'no replay-compatible Apple reports' -or
        (Test-Path -LiteralPath $extracted)) {
        throw "Capture without Apple reports was mishandled. $message"
    }

    $secondVendor = '{"kind":"collection","us":0,"source":4,"deviceType":"hid","usagePage":65280}'
    $secondReport = '{"kind":"hid","us":80000,"source":4,"report":"31000000"}'
    $tick = '{"kind":"tick","us":81000}'
    $removed = '{"kind":"removed","us":82000,"source":1}'
    [IO.File]::WriteAllLines($capture, [string[]]($prefix + $secondVendor + $body + $secondReport + $tick + $removed + $summary))
    $message = (& $cli capture extract --file $capture --output $extracted 2>&1) -join "`n"
    if ($LASTEXITCODE -eq 0 -or $message -notmatch 'Multiple sources' -or (Test-Path -LiteralPath $extracted)) {
        throw "Multiple capture sources were mishandled. $message"
    }
    $null = & $cli capture extract --file $capture --source 2 --output $extracted
    if ($LASTEXITCODE -ne 0) { throw 'Explicit capture source selection failed.' }
    $lifecycle = @(Get-Content -LiteralPath $extracted -Tail 2)
    if ($lifecycle[0] -cne '{"ms":81,"event":"tick"}' -or $lifecycle[1] -cne '{"ms":82,"event":"disconnect"}') {
        throw 'Extraction did not preserve the timer and removal events.'
    }
    $message = (& $cli capture probe --device 'HID\UNRELATED' 2>&1) -join "`n"
    if ($LASTEXITCODE -eq 0 -or $message -notmatch 'No supported Magic Trackpad') {
        throw "Capture accepted an unrelated device. $message"
    }
    Write-Output 'Verified capture extraction, source selection, lifecycle events, and device scoping.'
}
finally {
    foreach ($file in $profile, $events, $report, $broken, ($broken + '.output'), $capture, $extracted) {
        if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file }
    }
    Remove-Item -LiteralPath $scratch
}
