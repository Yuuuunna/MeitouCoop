#requires -Version 7.0
[CmdletBinding()]
param(
    [ValidateNotNullOrEmpty()]
    [string] $Output = ('artifacts/releases/multiplayer-' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff')),
    [ValidateNotNullOrEmpty()]
    [string] $ValidationNote = '尚未完成实机验证。',
    [string] $GraphicsRuntimePath = '',
    [ValidatePattern('^\d+\.\d+\.\d+(-[0-9A-Za-z]+(\.[0-9A-Za-z]+)*)?$')]
    [string] $Version = ('0.34.0-local.' + (Get-Date -Format 'yyyyMMddHHmmss'))
)

$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw '此脚本在 Windows 上导出 win-x64 包。' }
$root = $PSScriptRoot
$outputRoot = [IO.Path]::GetFullPath($Output, $root)
if (Test-Path -LiteralPath $outputRoot) { throw "输出目录已存在，请选择新目录 $outputRoot" }

$head = git -C $root rev-parse HEAD
if ($LASTEXITCODE -ne 0) { throw '无法读取 Git HEAD。' }
$changes = git -C $root status --porcelain --untracked-files=normal
if ($LASTEXITCODE -ne 0) { throw '无法读取 Git 工作区状态。' }
$protocolSource = Join-Path $root 'src/Meitou.Simulation/Replication/Protocol/HubProtocol.cs'
$protocol = [regex]::Matches([IO.File]::ReadAllText($protocolSource), '(?m)^\s*public const int Version = (\d+);\s*$')
if ($protocol.Count -ne 1) { throw '无法确定 Replication 协议版本。' }

if (-not $GraphicsRuntimePath) { $GraphicsRuntimePath = $env:MEITOU_DLSS_PATH }
if (-not $GraphicsRuntimePath) { $GraphicsRuntimePath = $env:MEITOU_STREAMLINE_PATH }
if (-not $GraphicsRuntimePath -and (Test-Path -LiteralPath (Join-Path $root 'dlss-runtime') -PathType Container)) {
    $GraphicsRuntimePath = 'dlss-runtime'
}
if ($GraphicsRuntimePath) {
    $GraphicsRuntimePath = [IO.Path]::GetFullPath($GraphicsRuntimePath, $root)
    if (-not (Test-Path -LiteralPath $GraphicsRuntimePath -PathType Container)) { throw "图形运行库目录不存在 $GraphicsRuntimePath" }
}

$clientName = "Meitou-$Version-win-x64"
$serverName = "MeitouServer-$Version-win-x64"
$client = Join-Path $outputRoot $clientName
$server = Join-Path $outputRoot $serverName
New-Item -ItemType Directory -Path $outputRoot | Out-Null

Push-Location $root
try {
    $sdk = dotnet --version
    if ($LASTEXITCODE -ne 0 -or $sdk -notmatch '^11\.') { throw "导出需要 .NET 11 SDK，当前 SDK 为 $sdk" }
    & (Join-Path $root 'tools/scripts/package-release.ps1') -Version $Version -Rid win-x64 -Output $outputRoot -LocalWindowsStage
} finally {
    Pop-Location
}

New-Item -ItemType Directory -Path $server | Out-Null
Get-ChildItem -LiteralPath $client | Where-Object {
    $_.Name -notmatch '^(meitou-viewer|meitou-tools)\.' -and $_.Name -ne 'settings-schema.json'
} | Copy-Item -Destination $server -Recurse

if ($GraphicsRuntimePath) {
    Get-ChildItem -LiteralPath $GraphicsRuntimePath -File | Where-Object {
        $_.Name -match '^(sl\..+|nvngx_.+|NvLowLatencyVk|meitou_ngx|amd_fidelityfx_vk)\.dll$' -or $_.Name -like 'LICENSE*'
    } | Copy-Item -Destination $client
    $licenses = Join-Path $GraphicsRuntimePath 'licenses'
    if (Test-Path -LiteralPath $licenses -PathType Container) { Copy-Item -LiteralPath $licenses -Destination $client -Recurse }
}

@'
@echo off
setlocal
cd /d "%~dp0"
MeitouClient.exe %*
if errorlevel 1 pause
'@ | Set-Content -LiteralPath (Join-Path $client 'start-client.cmd') -Encoding ascii
Copy-Item -LiteralPath (Join-Path $client 'start-client.cmd') -Destination (Join-Path $client 'start-client-player1.cmd')
@'
@echo off
setlocal
cd /d "%~dp0"
MeitouClient.exe --player-key "%LOCALAPPDATA%\MeitouCoop\accounts\local-player2\player.key" %*
if errorlevel 1 pause
'@ | Set-Content -LiteralPath (Join-Path $client 'start-client-player2.cmd') -Encoding ascii

@'
@echo off
setlocal
if not defined MEITOU_DATA_DIR set "MEITOU_DATA_DIR=%~dp0server-data"
if not exist "%MEITOU_DATA_DIR%\." mkdir "%MEITOU_DATA_DIR%" || exit /b 1
pushd "%MEITOU_DATA_DIR%" || exit /b 1
set "world="
if "%~1"=="" set "world=--new-game"
if "%~1"=="" for /d %%D in (save\*) do if exist "%%D\quick.save" set "world=--continue"
"%~dp0MeitouClient.exe" --server --no-gpu --utf8-names %world% %*
set "result=%errorlevel%"
popd
if not "%result%"=="0" pause
exit /b %result%
'@ | Set-Content -LiteralPath (Join-Path $server 'start-server.cmd') -Encoding ascii

@'
{
  "listen": 27800,
  "transport": "udp",
  "playerMode": "clans",
  "pauseWhenEmpty": true,
  "shareMods": true
}
'@ | Set-Content -LiteralPath (Join-Path $server 'meitou.server.json') -Encoding utf8

$readme = @"
Meitou $Version 多人测试包，Windows x64，自包含 .NET 11。

解压客户端，运行 start-client.cmd。在多人游戏中输入服务端地址，本机可填 localhost:27800。
同一台电脑测试第二个玩家时使用 start-client-player2.cmd。
客户端附带 meitou-tools.exe，可用 mod-check <存档目录> 检查 Mod 确定性。

解压服务端，运行 start-server.cmd。默认使用 FreeClans 和 UDP 27800。
开服选项在 meitou.server.json，存档默认写入 server-data/save。
首次无存档时开新世界，之后启动时继续。也可以传入 --load <存档目录> 指定要加载的存档。
两端均需提供自己的 Kenshi 数据。设置 KENSHI_PATH，或参考 meitou.local.example.json。

本次构建验证 $ValidationNote
"@
$readme | Set-Content -LiteralPath (Join-Path $outputRoot '实机测试说明.txt') -Encoding utf8
$sums = foreach ($folder in @($client, $server)) {
    $readme | Set-Content -LiteralPath (Join-Path $folder 'README.txt') -Encoding utf8
    '{"kenshiPath":"C:\\Games\\Kenshi"}' | Set-Content -LiteralPath (Join-Path $folder 'meitou.local.example.json') -Encoding utf8
    $assemblies = foreach ($file in (Get-ChildItem -LiteralPath $folder -File -Filter 'Meitou*')) {
        if ($file.Extension -notin @('.dll', '.exe')) { continue }
        @{ name = $file.Name; sha256 = (Get-FileHash -LiteralPath $file.FullName).Hash }
    }
    @{
        version = $Version; configuration = 'Release'; runtime = 'win-x64'; selfContained = $true
        protocol = [int]$protocol[0].Groups[1].Value; sourceHead = $head
        includesUncommittedChanges = [bool]$changes; assemblies = @($assemblies)
    } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $folder 'build-info.json') -Encoding utf8
    $name = (Split-Path -Leaf $folder) + '.zip'
    $zip = Join-Path $outputRoot $name
    [IO.Compression.ZipFile]::CreateFromDirectory($folder, $zip, [IO.Compression.CompressionLevel]::Optimal, $true)
    "$((Get-FileHash -LiteralPath $zip).Hash)  $name"
}
$sums | Set-Content -LiteralPath (Join-Path $outputRoot 'SHA256SUMS.txt') -Encoding ascii
Write-Host "已导出客户端和服务端 $outputRoot"
