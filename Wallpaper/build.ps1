param(
    [string]$OutputDirectory = (Join-Path (Split-Path $PSScriptRoot -Parent) 'build'),
    [string]$BuildTag = '',
    [string]$BuildUtc = ''
)
$ErrorActionPreference = 'Stop'

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw '.NET SDK(dotnet)를 찾지 못했습니다.'
}

$repoRoot = Split-Path $PSScriptRoot -Parent
if ([string]::IsNullOrWhiteSpace($BuildTag) -or [string]::IsNullOrWhiteSpace($BuildUtc)) {
    $gitCmd = Get-Command git -ErrorAction SilentlyContinue
    if ($gitCmd) {
        try {
            $sha = (& git -C $repoRoot rev-parse --short=7 HEAD 2>$null | Out-String).Trim()
            $commitIso = (& git -C $repoRoot show -s --format=%cI HEAD 2>$null | Out-String).Trim()
            $dirty = (& git -C $repoRoot status --porcelain 2>$null | Out-String).Trim()
            if ($sha -and $commitIso) {
                $stamp = if ([string]::IsNullOrWhiteSpace($dirty)) { [DateTimeOffset]::Parse($commitIso) } else { [DateTimeOffset]::UtcNow }
                $kst = $stamp.ToOffset([TimeSpan]::FromHours(9))
                if ([string]::IsNullOrWhiteSpace($BuildTag)) {
                    $BuildTag = 'v' + $kst.ToString('yyyy.MM.dd') + '-' + $sha
                }
                if ([string]::IsNullOrWhiteSpace($BuildUtc)) {
                    $BuildUtc = $stamp.ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
                }
            }
        } catch { }
    }
}

$project = Join-Path $PSScriptRoot 'Wallpaper.csproj'
$publishArgs = @('publish', $project, '-c', 'Release', '-o', $OutputDirectory, '--nologo')
if (-not [string]::IsNullOrWhiteSpace($BuildTag)) { $publishArgs += ('-p:WallpaperBuildTag=' + $BuildTag) }
if (-not [string]::IsNullOrWhiteSpace($BuildUtc)) { $publishArgs += ('-p:WallpaperBuildUtc=' + $BuildUtc) }

& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { throw '빌드에 실패했습니다.' }
Write-Host ('빌드 완료: ' + (Join-Path $OutputDirectory 'Wallpaper.exe'))
