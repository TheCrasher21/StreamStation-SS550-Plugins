$ErrorActionPreference = "Stop"
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (!(Test-Path $csc)) { throw "No se encontró csc.exe en $csc" }

Write-Host "=== Compilando SuiteHost ==="
& $csc /nologo /target:winexe /optimize+ /out:"suite-host\SuiteHost.exe" /r:System.Web.Extensions.dll "suite-host\SuiteHost.cs"

$compileList = @(
  @{ dir="fps-counter-plugin"; exe="FpsCounterPlugin.exe"; refs=@("System.Drawing.dll","System.Web.Extensions.dll") },
  @{ dir="hw-monitor-plugin"; exe="HwMonitorPlugin.exe"; refs=@("System.Drawing.dll","System.Web.Extensions.dll") },
  @{ dir="disk-monitor-plugin"; exe="DiskMonitorPlugin.exe"; refs=@("System.Drawing.dll","System.Web.Extensions.dll") },
  @{ dir="game-status-plugin"; exe="GameStatusPlugin.exe"; refs=@("System.Drawing.dll","System.Web.Extensions.dll","System.Net.Http.dll") },
  @{ dir="steam-dl-plugin"; exe="SteamDlPlugin.exe"; refs=@("System.Drawing.dll","System.Web.Extensions.dll") },
  @{ dir="now-playing-plugin"; exe="NowPlayingPlugin.exe"; refs=@("System.Drawing.dll","System.Web.Extensions.dll","System.Runtime.dll","C:\Windows\System32\WinMetadata\Windows.Foundation.winmd","C:\Windows\System32\WinMetadata\Windows.Media.winmd","C:\Windows\System32\WinMetadata\Windows.Storage.winmd") },
  @{ dir="audio-switch-plugin"; exe="AudioSwitchPlugin.exe"; refs=@("System.Drawing.dll","System.Web.Extensions.dll") },
  @{ dir="inzone-battery-plugin"; exe="InzoneBatteryPlugin.exe"; refs=@("System.Drawing.dll","System.Web.Extensions.dll") },
  @{ dir="bt-battery-plugin"; exe="BtBatteryPlugin.exe"; refs=@("System.Drawing.dll","System.Web.Extensions.dll") },
  @{ dir="phone-notifs-plugin"; exe="PhoneNotifsPlugin.exe"; refs=@("System.Drawing.dll","System.Web.Extensions.dll","System.Runtime.dll","C:\Windows\System32\WinMetadata\Windows.Foundation.winmd","C:\Windows\System32\WinMetadata\Windows.UI.winmd","C:\Windows\System32\WinMetadata\Windows.ApplicationModel.winmd") },
  @{ dir="lights-plugin"; exe="LightsPlugin.exe"; refs=@("System.Drawing.dll","System.Web.Extensions.dll","System.Net.Http.dll") },
  @{ dir="weather-plugin"; exe="WeatherPlugin.exe"; refs=@("System.Drawing.dll","System.Web.Extensions.dll","System.Net.Http.dll") },
  @{ dir="uptime-plugin"; exe="UptimePlugin.exe"; refs=@("System.Drawing.dll","System.Web.Extensions.dll") },
  @{ dir="timer-plugin"; exe="TimerPlugin.exe"; refs=@("System.Drawing.dll","System.Web.Extensions.dll") },
  @{ dir="always-on-top-plugin"; exe="AlwaysOnTopPlugin.exe"; refs=@("System.Drawing.dll","System.Web.Extensions.dll") },
  @{ dir="screen-off-plugin"; exe="ScreenOffPlugin.exe"; refs=@("System.Drawing.dll","System.Web.Extensions.dll") },
  @{ dir="snip-plugin"; exe="SnipPlugin.exe"; refs=@("System.Drawing.dll","System.Web.Extensions.dll") },
  @{ dir="recycle-bin-plugin"; exe="RecycleBinPlugin.exe"; refs=@("System.Drawing.dll","System.Web.Extensions.dll") },
  @{ dir="kill-app-plugin"; exe="KillAppPlugin.exe"; refs=@("System.Drawing.dll","System.Web.Extensions.dll") },
  @{ dir="restart-ss-plugin"; exe="RestartSsPlugin.exe"; refs=@("System.Drawing.dll","System.Web.Extensions.dll") }
)

foreach ($c in $compileList) {
  Write-Host "Compilando $($c.dir)..."
  $refArgs = $c.refs | ForEach-Object { "/r:$_" }
  & $csc /nologo /target:winexe /optimize+ /out:"$($c.dir)\$($c.exe)" @refArgs "$($c.dir)\Program.cs"
  if ($LASTEXITCODE -ne 0) { throw "Error compilando $($c.dir)" }
}

Write-Host "=== Empaquetando dist/*.zip ==="
New-Item -ItemType Directory -Path "dist" -Force | Out-Null
$bundles = @("com.streamcraft.pc.sdPlugin", "com.streamcraft.gaming.sdPlugin", "com.streamcraft.battery.sdPlugin", "com.streamcraft.utils.sdPlugin")
$pluginsRoot = "$env:APPDATA\HotSpot\StreamDock\plugins"
foreach ($b in $bundles) {
  $src = Join-Path $pluginsRoot $b
  if (Test-Path $src) {
    $zipPath = "dist\$($b -replace '\.sdPlugin$','.zip')"
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
    $tmpStage = Join-Path $env:TEMP ("sc_stage_" + $b)
    if (Test-Path $tmpStage) { Remove-Item $tmpStage -Recurse -Force }
    New-Item -ItemType Directory -Path $tmpStage -Force | Out-Null
    Copy-Item "$src\*" $tmpStage -Recurse -Force -Exclude "*.log","*.old"
    Compress-Archive -Path $tmpStage -DestinationPath $zipPath -CompressionLevel Optimal
    Remove-Item $tmpStage -Recurse -Force
    Write-Host "Creado: $zipPath"
  }
}
Write-Host "LISTO!"
