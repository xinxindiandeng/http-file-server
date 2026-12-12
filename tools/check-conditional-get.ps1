# 条件请求自检：首次 200 带 ETag/Last-Modified，重复请求 304，Range 仍为 206。
# 用法：pwsh -File tools/check-conditional-get.ps1（需先 dotnet build）
$ErrorActionPreference = 'Stop'

$exe = Join-Path $PSScriptRoot '..\src\artifacts\bin\HFS.Server\debug\HFS.Server.exe'
$root = Join-Path ([IO.Path]::GetTempPath()) "hfs-check-$PID"
New-Item -ItemType Directory -Path $root -Force | Out-Null
Set-Content -LiteralPath (Join-Path $root 'probe.txt') -Value 'hello conditional get' -NoNewline

$env:HFS_Hfs__Port = '18181'
$env:HFS_Hfs__BindAddress = '127.0.0.1'
$env:HFS_Hfs__RootPath = $root
$proc = Start-Process -FilePath $exe -WorkingDirectory (Split-Path $exe) -PassThru -WindowStyle Hidden

try {
    $url = 'http://127.0.0.1:18181/api/filesystem/download?path=/probe.txt'
    $head = $null
    $deadline = (Get-Date).AddSeconds(20)
    while (-not $head -and (Get-Date) -lt $deadline) {
        try { $head = Invoke-WebRequest -Uri $url -Method Head -UseBasicParsing } catch { Start-Sleep -Milliseconds 300 }
    }
    if (-not $head) { throw '服务未在 20 秒内启动' }
    if ($head.StatusCode -ne 200) { throw "首次请求应为 200，实际 $($head.StatusCode)" }
    if (-not $head.Headers.ETag) { throw '响应缺少 ETag' }
    if (-not $head.Headers['Last-Modified']) { throw '响应缺少 Last-Modified' }

    $byEtag = Invoke-WebRequest -Uri $url -Headers @{ 'If-None-Match' = [string]$head.Headers.ETag } -UseBasicParsing -SkipHttpErrorCheck
    if ($byEtag.StatusCode -ne 304) { throw "If-None-Match 应为 304，实际 $($byEtag.StatusCode)" }

    $byTime = Invoke-WebRequest -Uri $url -Headers @{ 'If-Modified-Since' = [string]$head.Headers['Last-Modified'] } -UseBasicParsing -SkipHttpErrorCheck
    if ($byTime.StatusCode -ne 304) { throw "If-Modified-Since 应为 304，实际 $($byTime.StatusCode)" }

    $range = Invoke-WebRequest -Uri $url -Headers @{ Range = 'bytes=0-3' } -UseBasicParsing -SkipHttpErrorCheck
    if ($range.StatusCode -ne 206) { throw "Range 应为 206，实际 $($range.StatusCode)" }

    Write-Host 'OK: 200 -> 304 (ETag / If-Modified-Since), Range 206'
}
finally {
    Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
    $proc.WaitForExit(5000) | Out-Null
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue

    # 自检不把运行期文件留在编译输出目录里
    $outDir = Split-Path $exe
    foreach ($name in 'data', 'hfs-jwt.key', 'uploads-tmp', 'logs', 'root_share', 'hfs-cert.pfx', 'hfs-settings.json') {
        Remove-Item -LiteralPath (Join-Path $outDir $name) -Recurse -Force -ErrorAction SilentlyContinue
    }
}
