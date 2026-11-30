param([string]$Python, [string]$LlamaArchive, [string]$Wheelhouse, [string]$PythonArchive, [switch]$ShowProgress)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$data = Join-Path $PSScriptRoot 'data'
$ai = Join-Path $data 'ai'
$venv = Join-Path $data '.venv'
$localPython = Join-Path $data '.python312'
$readyPath = Join-Path $data '.setup-ready'
$progressPath = Join-Path $data '.setup-progress'
$logPath = Join-Path $data 'setup.log'
$pythonUrl = 'https://api.nuget.org/v3-flatcontainer/python/3.12.10/python.3.12.10.nupkg'
$pythonSha256 = '0EB85C2DFCCCCF1B17352DE4C397F69194035B7D37149EACC16F1147D93DE3B8'
$llamaUrl = 'https://github.com/ggml-org/llama.cpp/releases/download/b12758/llama-b12758-bin-win-vulkan-x64.zip'
$llamaSha256 = '45902F11E019FA8FC1ACC9A815CC230A1A590FD2F64109124550BBB969585123'
$checkPython = 'import sys; sys.exit(int(not ((3,10) <= sys.version_info[:2] <= (3,12) and sys.maxsize > 2**32)))'
$checkLibraries = 'import ctranslate2, cv2, numpy, sentencepiece, rapidocr_onnxruntime, windows_capture'
$nativeFiles = @('llama.dll', 'ggml.dll', 'ggml-base.dll', 'ggml-cpu-x64.dll', 'ggml-vulkan.dll', 'libomp.dll')
$failure = 'prepare'
$setupLock = $null

function Write-SetupStatus([string]$Status) {
    if ($ShowProgress) { [IO.File]::WriteAllText($progressPath, $Status) }
}

function Invoke-NativeChecked([string]$Program, [string[]]$Arguments) {
    $global:LASTEXITCODE = -1
    if ($ShowProgress) {
        $ErrorActionPreference = 'Continue'
        & $Program @Arguments 2>&1 | Out-File -LiteralPath $logPath -Encoding UTF8 -Append
    }
    else { & $Program @Arguments }
    if ($LASTEXITCODE -ne 0) {
        throw "Setup command failed ($LASTEXITCODE): $Program"
    }
}

function Test-Native([string]$Program, [string[]]$Arguments) {
    $ErrorActionPreference = 'SilentlyContinue'
    $global:LASTEXITCODE = -1
    & $Program @Arguments *> $null
    return ($LASTEXITCODE -eq 0)
}

function Test-PythonLauncher([string]$Launcher, [string]$Version) {
    return (Test-Native $Launcher @($Version, '-c', $checkPython))
}

function Get-SetupLock {
    $deadline = [DateTime]::UtcNow.AddMinutes(8)
    do {
        try {
            return [IO.File]::Open((Join-Path $data '.setup-lock'), 'OpenOrCreate', 'ReadWrite', 'None')
        }
        catch [IO.IOException] {
            if ([DateTime]::UtcNow -ge $deadline) { throw }
            Start-Sleep -Seconds 1
        }
    } while ($true)
}

function Move-ManagedDirectoryAside([string]$Path) {
    $Path = [IO.Path]::GetFullPath($Path)
    $prefix = [IO.Path]::GetFullPath($data) + [IO.Path]::DirectorySeparatorChar
    if (-not $Path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'The setup directory is outside the application data folder.'
    }
    if ([IO.Directory]::Exists($Path)) {
        [IO.Directory]::Move($Path, ($Path + '-backup-' + [Guid]::NewGuid().ToString('N')))
    }
}

function Get-ArchiveSha256([string]$Path) {
    $file = [IO.File]::OpenRead($Path)
    $algorithm = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($algorithm.ComputeHash($file)).Replace('-', '') }
    finally {
        $algorithm.Dispose()
        $file.Dispose()
    }
}

function Get-OfficialArchive([string]$Url, [string]$Path) {
    $request = [Net.WebRequest]::CreateHttp($Url)
    $request.Timeout = 120000
    $request.ReadWriteTimeout = 120000
    $request.UserAgent = 'GameTranslate setup'
    $response = $request.GetResponse()
    try {
        $stream = $response.GetResponseStream()
        try {
            $destination = [IO.File]::Create($Path)
            try { $stream.CopyTo($destination) }
            finally { $destination.Dispose() }
        }
        finally { $stream.Dispose() }
    }
    finally { $response.Dispose() }
}

function Install-LocalPython([string]$ArchivePath) {
    if ((Get-ArchiveSha256 $ArchivePath) -ne $pythonSha256) {
        throw 'The CPython package SHA-256 does not match.'
    }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $temporary = Join-Path $data ('.python312-stage-' + [Guid]::NewGuid().ToString('N'))
    $prefix = [IO.Path]::GetFullPath($temporary) + [IO.Path]::DirectorySeparatorChar
    if (-not $prefix.StartsWith([IO.Path]::GetFullPath($data) + [IO.Path]::DirectorySeparatorChar,
        [StringComparison]::OrdinalIgnoreCase)) { throw 'Invalid Python staging path.' }
    $archive = [IO.Compression.ZipFile]::OpenRead($ArchivePath)
    try {
        foreach ($entry in $archive.Entries) {
            if (-not $entry.Name -or -not $entry.FullName.StartsWith('tools/')) { continue }
            $destination = [IO.Path]::GetFullPath((Join-Path $temporary $entry.FullName.Substring(6)))
            if (-not $destination.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
                throw 'The CPython archive has an invalid entry.'
            }
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination))
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $destination, $false)
        }
        Invoke-NativeChecked (Join-Path $temporary 'python.exe') @('-c', $checkPython)
        Move-ManagedDirectoryAside $localPython
        [IO.Directory]::Move($temporary, $localPython)
    }
    finally {
        $archive.Dispose()
        if ([IO.Directory]::Exists($temporary)) { [IO.Directory]::Delete($temporary, $true) }
    }
}

function Install-InferenceRuntime([string]$ArchivePath) {
    if ((Get-ArchiveSha256 $ArchivePath) -ne $llamaSha256) {
        throw 'The llama.cpp archive SHA-256 does not match.'
    }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead($ArchivePath)
    try {
        $files = $archive.Entries | Where-Object {
            $_.FullName -match '^(llama|ggml(?:-base|-cpu-[a-z0-9]+|-vulkan)?|libomp)\.dll$' -or
            $_.FullName -eq 'LICENSE-LLVM-OpenMP'
        }
        foreach ($required in $nativeFiles) {
            if ($required -notin $files.FullName) { throw "Missing llama.cpp file: $required" }
        }
        foreach ($entry in $files) {
            $destination = Join-Path $ai $entry.Name
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $destination, $true)
        }
    }
    finally { $archive.Dispose() }
}

try {
    if (-not (Test-Path -LiteralPath (Join-Path $ai 'Hy-MT2-1.8B-Q4_K_M.gguf'))) {
        $failure = 'model'
        throw 'Hy-MT2 model is missing. Extract the full Windows ZIP before running setup.'
    }
    $setupLock = Get-SetupLock
    if ($ShowProgress) {
        [IO.File]::WriteAllText($logPath, "GameTranslate setup $(Get-Date -Format o)`r`n", [Text.Encoding]::UTF8)
    }
    Write-SetupStatus 'verify'
    $environmentPython = Join-Path $venv 'Scripts\python.exe'
    $missingNative = @($nativeFiles | Where-Object { -not (Test-Path -LiteralPath (Join-Path $ai $_)) })
    if ($missingNative.Count -eq 0 -and (Test-Path -LiteralPath $environmentPython) -and
        (Test-Native $environmentPython @('-c', $checkLibraries))) {
        [IO.File]::WriteAllText($readyPath, '1')
        Write-SetupStatus 'complete'
        exit 0
    }
    if (Test-Path -LiteralPath $readyPath) { Remove-Item -LiteralPath $readyPath }

    Write-SetupStatus 'python'
    $failure = 'python'
    $pythonArguments = @()
    $localPythonExe = Join-Path $localPython 'python.exe'
    if (-not $Python -and -not $PythonArchive) {
        if ((Test-Path -LiteralPath $localPythonExe) -and (Test-Native $localPythonExe @('-c', $checkPython))) {
            $Python = $localPythonExe
        }
    }
    if (-not $Python -and -not $PythonArchive) {
        $launcher = Get-Command 'py.exe' -ErrorAction SilentlyContinue
        if ($launcher) {
            foreach ($version in @('-3.12-64', '-3.11-64', '-3.10-64')) {
                if (Test-PythonLauncher $launcher.Source $version) {
                    $Python = $launcher.Source
                    $pythonArguments = @($version)
                    break
                }
            }
        }
        if (-not $Python) {
            $command = Get-Command 'python.exe' -ErrorAction SilentlyContinue
            if ($command -and $command.Source -notlike '*\WindowsApps\*' -and
                (Test-Native $command.Source @('-c', $checkPython))) {
                $Python = $command.Source
            }
        }
    }
    if (-not $Python) {
        if ($PythonArchive) {
            Install-LocalPython (Resolve-Path -LiteralPath $PythonArchive).Path
        }
        else {
            $download = Join-Path $data ('python-download-' + [Guid]::NewGuid().ToString('N') + '.zip')
            try {
                Get-OfficialArchive $pythonUrl $download
                Install-LocalPython $download
            }
            finally {
                if (Test-Path -LiteralPath $download) { Remove-Item -LiteralPath $download }
            }
        }
        $Python = $localPythonExe
    }
    Invoke-NativeChecked $Python ($pythonArguments + @('-c', $checkPython))

    if (-not (Test-Path -LiteralPath $environmentPython) -or
        -not (Test-Native $environmentPython @('-c', 'import pip'))) {
        Move-ManagedDirectoryAside $venv
        Invoke-NativeChecked $Python ($pythonArguments + @('-m', 'venv', $venv))
    }
    Write-SetupStatus 'libraries'
    $failure = 'libraries'
    $packageSource = if ($Wheelhouse) {
        @('--no-index', '--find-links', (Resolve-Path -LiteralPath $Wheelhouse).Path)
    } else {
        @('--index-url', 'https://pypi.org/simple')
    }
    Invoke-NativeChecked $environmentPython (@('-m', 'pip', '--isolated', 'install',
        '--disable-pip-version-check', '--only-binary=:all:', '-r', (Join-Path $PSScriptRoot 'requirements.txt')) + $packageSource)

    Write-SetupStatus 'inference'
    $failure = 'inference'
    if ($LlamaArchive) {
        Install-InferenceRuntime (Resolve-Path -LiteralPath $LlamaArchive).Path
    }
    else {
        $temporary = Join-Path $data ('llama-download-' + [Guid]::NewGuid().ToString('N') + '.zip')
        try {
            Get-OfficialArchive $llamaUrl $temporary
            Install-InferenceRuntime $temporary
        }
        finally {
            if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary }
        }
    }
    Write-SetupStatus 'verify'
    $failure = 'verify'
    Invoke-NativeChecked $environmentPython @('-m', 'pip', 'check')
    Invoke-NativeChecked $environmentPython @('-c', $checkLibraries)
    [IO.File]::WriteAllText($readyPath, '1')
    Write-SetupStatus 'complete'
}
catch {
    if ($ShowProgress) {
        try {
            Add-Content -LiteralPath $logPath -Value ($_ | Out-String) -Encoding UTF8
            Write-SetupStatus ('error:' + $failure)
        }
        catch {}
    }
    Write-Error $_ -ErrorAction Continue
    exit 1
}
finally {
    if ($setupLock) { $setupLock.Dispose() }
}
