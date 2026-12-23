[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$MediaPath,
    [string]$FfmpegPath = 'C:\Program Files\Jellyfin\Server\ffmpeg.exe'
)

$ErrorActionPreference = 'Stop'
$pythonPath = Join-Path (Split-Path -Parent $PSScriptRoot) '.venv\Scripts\python.exe'
if (-not (Test-Path -LiteralPath $pythonPath -PathType Leaf)) {
    $pythonPath = 'python'
}

& $pythonPath (Join-Path $PSScriptRoot 'verify_packet_layout.py') $MediaPath --ffmpeg $FfmpegPath
if ($LASTEXITCODE -ne 0) {
    throw "Playback packet layout verification failed for $MediaPath"
}
