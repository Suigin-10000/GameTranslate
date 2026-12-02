param(
    [Parameter(Mandatory = $true)][string]$LlamaSource,
    [string]$Zig = 'zig.exe',
    [string]$Output = (Join-Path $PSScriptRoot 'build')
)

$ErrorActionPreference = 'Stop'
$source = Join-Path $PSScriptRoot 'src'
$data = Join-Path $Output 'data'
$ai = Join-Path $data 'ai'
New-Item -ItemType Directory -Path $ai -Force | Out-Null
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$application = -join @([char]0x30b2, [char]0x30fc, [char]0x30e0, [char]0x7ffb, [char]0x8a33)
$sources = @('Studio.cs', 'InstrumentSkin.cs', 'GpuPreview.cs', 'HardwareMeter.cs', 'AspectRatioWindow.cs') |
    ForEach-Object { Join-Path $source $_ }
& $compiler /nologo /unsafe /optimize+ /platform:x64 /codepage:65001 /target:winexe /main:Studio `
    /r:System.Web.Extensions.dll "/win32icon:$(Join-Path $source 'GameTranslate.ico')" `
    "/out:$(Join-Path $Output ($application + '.exe'))" @sources
if ($LASTEXITCODE -ne 0) { throw 'Windows UI compilation failed.' }

& $Zig cc -target x86_64-windows-gnu -O2 -shared -o (Join-Path $Output 'GameTranslateCapture.dll') `
    (Join-Path $source 'GpuCapture.c') -ld3d11 -ldxgi -ld3dcompiler_47 -ldwmapi -lole32 -lgdi32 -luser32 -luuid
if ($LASTEXITCODE -ne 0) { throw 'Capture DLL compilation failed.' }

$llama = (Resolve-Path -LiteralPath $LlamaSource).Path
& $Zig cc -target x86_64-windows-gnu -O2 -o (Join-Path $ai 'GameTranslateAI.exe') `
    -I (Join-Path $llama 'include') -I (Join-Path $llama 'ggml\include') (Join-Path $source 'local_ai.c')
if ($LASTEXITCODE -ne 0) { throw 'AI bridge compilation failed.' }

Copy-Item -LiteralPath @((Join-Path $source 'StudioWorker.py'), (Join-Path $source 'LocalAi.py')) -Destination $data
Copy-Item -LiteralPath @((Join-Path $PSScriptRoot 'Setup.cmd'), (Join-Path $PSScriptRoot 'Setup.ps1'),
    (Join-Path $PSScriptRoot 'requirements.txt'), (Join-Path $PSScriptRoot 'README.md'),
    (Join-Path $PSScriptRoot 'LICENSE'), (Join-Path $PSScriptRoot 'THIRD-PARTY.md')) -Destination $Output
$notices = Join-Path $Output 'notices'
New-Item -ItemType Directory -Path $notices -Force | Out-Null
foreach ($name in @('LICENSE-Zig.txt', 'LICENSE-MinGW-w64.txt')) {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot "notices\$name") -Destination $notices
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'docs') -Destination $Output -Recurse -Force
