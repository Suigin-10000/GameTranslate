param([string]$Python, [string]$LlamaArchive, [string]$Wheelhouse)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$data = Join-Path $PSScriptRoot 'data'
$ai = Join-Path $data 'ai'
$venv = Join-Path $data '.venv'
$llamaUrl = 'https://github.com/ggml-org/llama.cpp/releases/download/b12758/llama-b12758-bin-win-vulkan-x64.zip'
$llamaSha256 = '45902F11E019FA8FC1ACC9A815CC230A1A590FD2F64109124550BBB969585123'
$checkPython = 'import sys; sys.exit(int(not ((3,10) <= sys.version_info[:2] <= (3,12) and sys.maxsize > 2**32)))'

function Invoke-NativeChecked([string]$Program, [string[]]$Arguments) {
    & $Program @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "Setup command failed ($LASTEXITCODE): $Program"
    }
}

function Test-PythonLauncher([string]$Launcher, [string]$Version) {
    $ErrorActionPreference = 'SilentlyContinue'
    & $Launcher $Version -c $checkPython *> $null
    return ($LASTEXITCODE -eq 0)
}

function Install-InferenceRuntime([string]$ArchivePath) {
    if ((Get-FileHash -LiteralPath $ArchivePath -Algorithm SHA256).Hash -ne $llamaSha256) {
        throw 'The llama.cpp archive SHA-256 does not match.'
    }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead($ArchivePath)
    try {
        $files = $archive.Entries | Where-Object {
            $_.FullName -match '^(llama|ggml(?:-base|-cpu-[a-z0-9]+|-vulkan)?|libomp)\.dll$' -or
            $_.FullName -eq 'LICENSE-LLVM-OpenMP'
        }
        foreach ($required in @('llama.dll', 'ggml.dll', 'ggml-base.dll', 'ggml-cpu-x64.dll', 'ggml-vulkan.dll', 'libomp.dll')) {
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
    $pythonArguments = @()
    if (-not $Python) {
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
            if ($command) { $Python = $command.Source }
        }
    }
    if (-not $Python) { throw 'Install 64-bit Python 3.10, 3.11, or 3.12 from python.org first. See README.md.' }
    Invoke-NativeChecked $Python ($pythonArguments + @('-c', $checkPython))

    if (-not (Test-Path -LiteralPath (Join-Path $ai 'Hy-MT2-1.8B-Q4_K_M.gguf'))) {
        throw 'Hy-MT2 model is missing. Extract the full Windows ZIP before running setup.'
    }
    $environmentPython = Join-Path $venv 'Scripts\python.exe'
    if (-not (Test-Path -LiteralPath $environmentPython)) {
        Invoke-NativeChecked $Python ($pythonArguments + @('-m', 'venv', $venv))
    }
    $packageSource = if ($Wheelhouse) {
        @('--no-index', '--find-links', (Resolve-Path -LiteralPath $Wheelhouse).Path)
    } else {
        @('--index-url', 'https://pypi.org/simple')
    }
    Invoke-NativeChecked $environmentPython (@('-m', 'pip', '--isolated', 'install',
        '--only-binary=:all:', '-r', (Join-Path $PSScriptRoot 'requirements.txt')) + $packageSource)

    if ($LlamaArchive) {
        Install-InferenceRuntime (Resolve-Path -LiteralPath $LlamaArchive).Path
    }
    else {
        $temporary = Join-Path $data ('llama-download-' + [Guid]::NewGuid().ToString('N') + '.zip')
        try {
            Invoke-WebRequest -UseBasicParsing -Uri $llamaUrl -OutFile $temporary
            Install-InferenceRuntime $temporary
        }
        finally {
            if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary }
        }
    }
    Invoke-NativeChecked $environmentPython @('-m', 'pip', 'check')
    Invoke-NativeChecked $environmentPython @('-c',
        'import ctranslate2, cv2, numpy, sentencepiece, rapidocr_onnxruntime, windows_capture')
}
catch {
    Write-Error $_ -ErrorAction Continue
    exit 1
}
