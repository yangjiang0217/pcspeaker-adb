# 编译电脑端 PcSpeaker.exe
# 只用 Windows 自带的 .NET Framework 编译器，不需要 Visual Studio、不需要 NuGet。
# 用法：pwsh -NoProfile -File windows\build.ps1

$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$src = Join-Path $here 'PcSpeaker.cs'
$out = Join-Path $here 'PcSpeaker.exe'

# 优先用 64 位 Framework 编译器，找不到再退回 32 位
$candidates = @(
    'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe',
    'C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe'
)
$csc = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $csc) { throw '找不到 csc.exe，请确认系统已安装 .NET Framework 4.x' }

# 正在运行的实例会占用 exe，先停掉
Get-Process PcSpeaker -ErrorAction SilentlyContinue | Stop-Process -Force

Write-Host "[1/2] 编译（$csc）"
& $csc /nologo /target:exe /platform:x64 /optimize+ /out:$out $src
if ($LASTEXITCODE -ne 0) { throw '编译失败' }

Write-Host '[2/2] 完成'
Write-Host ("输出：" + $out)
Write-Host ("大小：" + [math]::Round((Get-Item $out).Length / 1024, 1) + " KB")
