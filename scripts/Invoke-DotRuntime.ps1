#requires -Version 7.4
# Call with a fresh attempt directory followed by the normal Runtime arguments.
param([string]$AttemptDirectory)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$started = [DateTimeOffset]::UtcNow
$dir = [IO.Directory]::CreateDirectory($AttemptDirectory).FullName
$marker = Join-Path $dir 'started.json'
# CreateNew also prevents concurrent callers from reusing this attempt.
$stream = [IO.File]::Open($marker, 'CreateNew', 'Write', 'Read')
try {
    $metadata = @{ startedUtc = $started.ToString('o'); processId = $PID; command = $args[0] }
    $bytes = [Text.Encoding]::UTF8.GetBytes(($metadata | ConvertTo-Json -Compress))
    $stream.Write($bytes, 0, $bytes.Length)
} finally {
    $stream.Dispose()
}
$stdout = Join-Path $dir 'stdout.log'
$stderr = Join-Path $dir 'stderr.log'
try {
    $exe = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
    # Prepare once on the host (repeat after Runtime source changes):
    # Submodule consumer: dotnet publish harness/scripts/Run-BotRuntime.cs -p:PublishAot=false --no-self-contained -o scripts/bin/dot-runtime
    # Standalone repo:    dotnet publish scripts/Run-BotRuntime.cs -p:PublishAot=false --no-self-contained -o scripts/bin/dot-runtime
    $cwdApp = Join-Path (Get-Location).Path 'scripts/bin/dot-runtime/Run-BotRuntime.dll'
    $scriptApp = Join-Path $PSScriptRoot 'bin/dot-runtime/Run-BotRuntime.dll'
    $app = if (Test-Path -LiteralPath $cwdApp -PathType Leaf) { $cwdApp } else { $scriptApp }
    if (!(Test-Path -LiteralPath $app -PathType Leaf)) {
        throw "Published Runtime missing: checked $cwdApp and $scriptApp. Run the host publish command in Invoke-DotRuntime.ps1."
    }
    & $exe exec $app @args 1> $stdout 2> $stderr
    $code = $LASTEXITCODE
} catch {
    [IO.File]::WriteAllText((Join-Path $dir 'launcher-error.txt'), $_.Exception.Message)
    throw
}
$result = @{ endedUtc = [DateTimeOffset]::UtcNow.ToString('o'); exitCode = $code }
$temp = Join-Path $dir 'completed.tmp'
[IO.File]::WriteAllText($temp, ($result | ConvertTo-Json -Compress))
[IO.File]::Move($temp, (Join-Path $dir 'completed.json'))
[Console]::Out.Write([IO.File]::ReadAllText($stdout))
[Console]::Error.Write([IO.File]::ReadAllText($stderr))
exit $code
