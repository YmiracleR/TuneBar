[CmdletBinding()]
param(
    [string]$Version,
    [switch]$Force,
    [switch]$StartApp,
    [switch]$Installer,
    [string]$InnoSetupCompiler
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$projectPath = Join-Path $repoRoot "TaskbarLyrics.App\TaskbarLyrics.App.csproj"
$publishRoot = Join-Path $repoRoot "publish"
$executableName = "BarTune.exe"

if ([string]::IsNullOrWhiteSpace($Version)) {
    $Version = Read-Host "Release version (for example 1.2.0)"
}

$Version = $Version.Trim()
if ($Version -notmatch '^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$') {
    throw "Invalid version: $Version. Use x.x.x format, for example 1.2.0."
}

$packageName = "BarTune-$Version"
$outputDirectory = Join-Path $publishRoot $packageName
$archivePath = Join-Path $publishRoot "$packageName.zip"
$installerName = "$packageName-Setup.exe"
$installerPath = Join-Path $publishRoot $installerName
$buildInstaller = $Installer.IsPresent -or -not [string]::IsNullOrWhiteSpace($InnoSetupCompiler)
$releaseTargets = @($outputDirectory, $archivePath)
if ($buildInstaller) {
    $releaseTargets += $installerPath
}

if ($buildInstaller) {
    if ([string]::IsNullOrWhiteSpace($InnoSetupCompiler)) {
        $InnoSetupCompiler = (Get-Command ISCC.exe -CommandType Application -ErrorAction SilentlyContinue |
            Select-Object -First 1).Source
        if (-not $InnoSetupCompiler) {
            $InnoSetupCompiler = @($env:ProgramFiles, ${env:ProgramFiles(x86)}) | Where-Object { $_ } |
                ForEach-Object { Join-Path $_ "Inno Setup 7\ISCC.exe" } |
                Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
        }
    }
    if (-not $InnoSetupCompiler -or -not (Test-Path -LiteralPath $InnoSetupCompiler -PathType Leaf)) {
        throw "Inno Setup 7 ISCC.exe is required. Install it or specify -InnoSetupCompiler."
    }
    $InnoSetupCompiler = (Resolve-Path -LiteralPath $InnoSetupCompiler).ProviderPath
}

$stagingRoot = Join-Path $publishRoot (".staging-" + [Guid]::NewGuid().ToString("N"))
$stagingPackage = Join-Path $stagingRoot $packageName
$stagingArchive = Join-Path $stagingRoot "$packageName.zip"
$stagingInstaller = Join-Path $stagingRoot $installerName

$keepStaging = $false
[IO.Directory]::CreateDirectory($publishRoot) | Out-Null
$releaseLock = [IO.File]::Open((Join-Path $publishRoot '.publish.lock'), 'OpenOrCreate', 'ReadWrite', 'None')

try {
    if (-not $Force -and ($releaseTargets | Where-Object { Test-Path -LiteralPath $_ })) {
        throw "Release artifacts for version $Version already exist. Use -Force to replace them."
    }

    $projectText = [IO.File]::ReadAllText($projectPath)
    if ([regex]::Matches($projectText, '<Version>[^<]+</Version>').Count -ne 1) {
        throw "Expected exactly one <Version> element in the project file."
    }

    if ($StartApp) {
        . (Join-Path $PSScriptRoot 'restart-app.ps1')
        Stop-TaskbarLyricsProcesses -Processes @(Get-TaskbarLyricsProcesses)
    }

    New-Item -ItemType Directory -Path $stagingPackage -Force | Out-Null
    Write-Host "Publishing BarTune $Version..." -ForegroundColor Cyan
    & dotnet publish $projectPath `
        -c Release `
        -r win-x64 `
        --self-contained true `
        -p:PublishSingleFile=true `
        -p:EnableCompressionInSingleFile=true `
        -p:DebugType=None `
        -p:DebugSymbols=false `
        "-p:Version=$Version" `
        -o $stagingPackage

    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE."
    }

    $executablePath = Join-Path $stagingPackage $executableName
    $requiredFiles = @($executableName, 'Assets/AppIcon/BarTune.ico', 'Web/Settings/settings.html')
    foreach ($relativePath in $requiredFiles) {
        if (-not (Test-Path -LiteralPath (Join-Path $stagingPackage $relativePath) -PathType Leaf)) {
            throw "Published payload is missing: $relativePath"
        }
    }
    $publishedVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($executablePath)
    $fileVersion = '{0}.{1}.{2}' -f $publishedVersion.FileMajorPart, $publishedVersion.FileMinorPart, $publishedVersion.FileBuildPart
    if ($fileVersion -ne $Version) {
        throw "Published executable version is $fileVersion. Expected $Version."
    }

    Write-Host "Creating ZIP archive..." -ForegroundColor Cyan
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory($stagingPackage, $stagingArchive, [IO.Compression.CompressionLevel]::Optimal, $true)

    if ($buildInstaller) {
        Write-Host "Building the Windows installer..." -ForegroundColor Cyan
        & $InnoSetupCompiler "/DAppVersion=$Version" "/DPayloadDir=$stagingPackage" "/O$stagingRoot" `
            (Join-Path $repoRoot "installer\TaskbarLyrics.iss")
        if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $stagingInstaller -PathType Leaf)) {
            throw "Installer build failed: $LASTEXITCODE. Expected $stagingInstaller."
        }
    }

    # Back up existing outputs by renaming them within the same volume. Restore them
    # if any of the new artifacts cannot be moved into place.
    $stagedArtifacts = @($stagingPackage, $stagingArchive)
    if ($buildInstaller) {
        $stagedArtifacts += $stagingInstaller
    }
    $backupDirectory = Join-Path $stagingRoot 'previous'
    New-Item -ItemType Directory -Path $backupDirectory | Out-Null
    $backups = @{}
    $installedArtifacts = @()

    try {
        for ($i = 0; $i -lt $releaseTargets.Count; $i++) {
            $target = $releaseTargets[$i]
            $staged = $stagedArtifacts[$i]
            $isDirectory = $i -eq 0
            if ($Force -and (Test-Path -LiteralPath $target)) {
                $backup = Join-Path $backupDirectory (Split-Path -Leaf $target)
                if (Test-Path -LiteralPath $target -PathType Container) {
                    [IO.Directory]::Move($target, $backup)
                } else {
                    [IO.File]::Move($target, $backup)
                }
                $backups[$target] = $backup
            }

            if ($isDirectory) {
                [IO.Directory]::Move($staged, $target)
            } else {
                [IO.File]::Move($staged, $target)
            }
            $installedArtifacts += $i
        }

        $updatedProjectText = $projectText -replace '<Version>[^<]+</Version>', "<Version>$Version</Version>"
        if ($updatedProjectText -cne $projectText) {
            if ([IO.File]::ReadAllText($projectPath) -cne $projectText) {
                throw "The project file changed during publishing. Retry with the latest source."
            }
            $stagedProject = Join-Path $stagingRoot 'app.csproj'
            [IO.File]::WriteAllText($stagedProject, $updatedProjectText, [Text.UTF8Encoding]::new($false))
            [IO.File]::Replace($stagedProject, $projectPath, (Join-Path $backupDirectory 'app.csproj'))
        }
    } catch {
        # Keep the staging directory if rollback itself fails so the previous artifacts remain recoverable.
        $keepStaging = $true
        foreach ($i in $installedArtifacts) {
            if ($i -eq 0) {
                [IO.Directory]::Move($releaseTargets[$i], $stagedArtifacts[$i])
            } else {
                [IO.File]::Move($releaseTargets[$i], $stagedArtifacts[$i])
            }
        }
        foreach ($target in $backups.Keys) {
            $backup = $backups[$target]
            if (Test-Path -LiteralPath $backup -PathType Container) {
                [IO.Directory]::Move($backup, $target)
            } else {
                [IO.File]::Move($backup, $target)
            }
        }
        $keepStaging = $false
        throw
    }

    Write-Host "Release completed." -ForegroundColor Green
    Write-Host "Version: $Version"
    Write-Host "Directory: $outputDirectory"
    Write-Host "Archive: $archivePath"
    Write-Host "SHA256: $((Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash.ToLowerInvariant())"
    if ($buildInstaller) {
        Write-Host "Installer: $installerPath"
        Write-Host "Installer SHA256: $((Get-FileHash -LiteralPath $installerPath -Algorithm SHA256).Hash.ToLowerInvariant())"
    }
    Write-Host "Project version updated: $projectPath"
    if ($StartApp) {
        $publishedExe = Join-Path $outputDirectory $executableName
        $appProcess = Start-Process -FilePath $publishedExe -WorkingDirectory $outputDirectory -PassThru
        try {
            if ($appProcess.WaitForExit(3500)) {
                throw "BarTune exited after launch with code $($appProcess.ExitCode). Executable: $publishedExe"
            }
            Write-Host "Started $publishedExe (PID $($appProcess.Id))."
        } finally {
            $appProcess.Dispose()
        }
    }
}
finally {
    $releaseLock.Dispose()
    if ($keepStaging) {
        Write-Warning "Release rollback was interrupted. Check the staged artifacts in $stagingRoot."
    } elseif (Test-Path -LiteralPath $stagingRoot) {
        $resolvedStaging = [IO.Path]::GetFullPath($stagingRoot)
        $expectedPublishRoot = [IO.Path]::GetFullPath($publishRoot)
        if (-not [string]::Equals((Split-Path -Parent $resolvedStaging), $expectedPublishRoot, [StringComparison]::OrdinalIgnoreCase) -or
            (Split-Path -Leaf $resolvedStaging) -notmatch '^\.staging-[0-9a-f]{32}$') {
            throw "Unsafe staging cleanup path: $resolvedStaging"
        }
        Remove-Item -LiteralPath $stagingRoot -Recurse -Force
    }
}
