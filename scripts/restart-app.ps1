<#
.SYNOPSIS
Restarts the local TuneBar application.

.DESCRIPTION
The default mode stops TuneBar in the current Windows session and runs the
application in the foreground. Use -StopOnly to stop the application without
starting it, or -NoWait to start it in the background and return after the
application process is observed.
#>
[CmdletBinding()]
param(
    [switch]$StopOnly,
    [switch]$NoWait
)

$ErrorActionPreference = 'Stop'

$script:TuneBarProcessName = 'TuneBar'
$script:LegacyTuneBarProcessName = 'BarTune'
$script:ShutdownGracePeriodMilliseconds = 800
$script:StartupPollMilliseconds = 250
$script:StartupTimeoutSeconds = 30
$script:RestartLogDirectoryName = 'tmp\restart-logs'

function Resolve-RestartMode {
    [CmdletBinding()]
    param(
        [switch]$StopOnly,
        [switch]$NoWait
    )

    if ($StopOnly -and $NoWait) {
        throw 'The -StopOnly and -NoWait switches cannot be used together.'
    }

    if ($StopOnly) {
        return 'StopOnly'
    }

    if ($NoWait) {
        return 'NoWait'
    }

    return 'Foreground'
}

function Select-TuneBarProcesses {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [AllowNull()]
        [AllowEmptyCollection()]
        [object[]]$Processes
    )

    return @(
        foreach ($process in $Processes) {
            if ($null -ne $process -and $process.ProcessName -in @($script:TuneBarProcessName, $script:LegacyTuneBarProcessName)) {
                $process
            }
        }
    )
}

function Get-TuneBarProcesses {
    [CmdletBinding()]
    param([switch]$IncludeLegacy)

    $sessionId = (Get-Process -Id $PID).SessionId
    $names = @($script:TuneBarProcessName)
    if ($IncludeLegacy) { $names += $script:LegacyTuneBarProcessName }
    $candidates = @(Get-Process -Name $names -ErrorAction SilentlyContinue |
        Where-Object SessionId -EQ $sessionId)
    return @(Select-TuneBarProcesses -Processes $candidates)
}

function Test-ProcessStillRunning {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [System.Diagnostics.Process]$Process
    )

    try {
        return (-not [bool]$Process.HasExited)
    }
    catch [System.InvalidOperationException] {
        return $false
    }
}

function Stop-TuneBarProcesses {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [AllowNull()]
        [AllowEmptyCollection()]
        [System.Diagnostics.Process[]]$Processes
    )

    $selectedProcesses = @(Select-TuneBarProcesses -Processes $Processes)
    foreach ($process in $selectedProcesses) {
        if (-not (Test-ProcessStillRunning -Process $process)) {
            continue
        }

        try {
            if ($process.MainWindowHandle -ne [IntPtr]::Zero) {
                $null = $process.CloseMainWindow()
            }
        }
        catch [System.InvalidOperationException] {
            continue
        }
        catch [System.ComponentModel.Win32Exception] {
            Write-Verbose 'A graceful close request could not be sent; force termination will be attempted.'
        }
    }

    if ($selectedProcesses.Count -eq 0) {
        return
    }

    Start-Sleep -Milliseconds $script:ShutdownGracePeriodMilliseconds
    foreach ($process in $selectedProcesses) {
        if (-not (Test-ProcessStillRunning -Process $process)) {
            continue
        }

        try {
            Stop-Process -InputObject $process -Force -ErrorAction Stop
        }
        catch [System.InvalidOperationException] {
            Write-Verbose 'A selected TuneBar process exited during shutdown.'
        }
        catch [System.ArgumentException] {
            Write-Verbose 'A selected TuneBar process exited before force termination.'
        }
    }
}

function Start-TuneBarAndWait {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [string]$RepositoryRoot
    )

    $logDirectory = Join-Path $RepositoryRoot $script:RestartLogDirectoryName
    $null = New-Item -ItemType Directory -Path $logDirectory -Force
    $logIdentity = '{0:yyyyMMdd-HHmmssfff}-{1}-{2}' -f `
        [DateTime]::Now, `
        $PID, `
        ([Guid]::NewGuid().ToString('N'))
    $standardOutputPath = Join-Path $logDirectory "$logIdentity.stdout.log"
    $standardErrorPath = Join-Path $logDirectory "$logIdentity.stderr.log"

    $launcher = Start-Process `
        -FilePath 'dotnet' `
        -ArgumentList @('run', '--project', 'TuneBar.App', '--no-build', '--no-restore') `
        -WorkingDirectory $RepositoryRoot `
        -WindowStyle Hidden `
        -RedirectStandardOutput $standardOutputPath `
        -RedirectStandardError $standardErrorPath `
        -PassThru

    $deadline = [DateTime]::UtcNow.AddSeconds($script:StartupTimeoutSeconds)
    while ([DateTime]::UtcNow -lt $deadline) {
        if (@(Get-TuneBarProcesses).Count -gt 0) {
            return
        }

        if ($launcher.HasExited) {
            $failureDetails = Get-LauncherFailureDetails `
                -StandardOutputPath $standardOutputPath `
                -StandardErrorPath $standardErrorPath
            throw "dotnet run exited with code $($launcher.ExitCode) before $script:TuneBarProcessName was detected.$failureDetails"
        }

        Start-Sleep -Milliseconds $script:StartupPollMilliseconds
    }

    $failureDetails = Get-LauncherFailureDetails `
        -StandardOutputPath $standardOutputPath `
        -StandardErrorPath $standardErrorPath
    throw "Timed out after $script:StartupTimeoutSeconds seconds waiting for $script:TuneBarProcessName to start.$failureDetails"
}

function Get-LauncherFailureDetails {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [string]$StandardOutputPath,

        [Parameter(Mandatory)]
        [string]$StandardErrorPath
    )

    $lines = @(
        foreach ($path in @($StandardErrorPath, $StandardOutputPath)) {
            if (Test-Path -LiteralPath $path) {
                Get-Content -LiteralPath $path -Tail 20
            }
        }
    )
    $logSummary = " Launcher logs: '$StandardOutputPath', '$StandardErrorPath'."
    if ($lines.Count -eq 0) {
        return $logSummary
    }

    return "$logSummary$([Environment]::NewLine)$($lines -join [Environment]::NewLine)"
}

function Invoke-TuneBarBuild {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [string]$RepositoryRoot
    )

    $solutionPath = Join-Path $RepositoryRoot 'TuneBar.sln'
    & dotnet build $solutionPath --no-restore
    if ($LASTEXITCODE -ne 0) {
        throw "TuneBar solution build failed with exit code $LASTEXITCODE."
    }
}

function Invoke-Restart {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [string]$RepositoryRoot,
        [switch]$StopOnly,
        [switch]$NoWait
    )

    $mode = Resolve-RestartMode -StopOnly:$StopOnly -NoWait:$NoWait
    $existingProcesses = @(Get-TuneBarProcesses -IncludeLegacy)
    Stop-TuneBarProcesses -Processes $existingProcesses

    if ($mode -eq 'StopOnly') {
        return
    }

    Invoke-TuneBarBuild -RepositoryRoot $RepositoryRoot

    if ($mode -eq 'NoWait') {
        Start-TuneBarAndWait -RepositoryRoot $RepositoryRoot
        return
    }

    & dotnet run --project TuneBar.App --no-build --no-restore
}

$repositoryRoot = Split-Path -Parent $PSScriptRoot

# Dot-sourcing exposes pure helpers to the script-level regression test without
# stopping or starting a live application process.
if ($MyInvocation.InvocationName -eq '.') {
    return
}

Set-Location $repositoryRoot
Invoke-Restart -RepositoryRoot $repositoryRoot -StopOnly:$StopOnly -NoWait:$NoWait
