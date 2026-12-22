<#
  install-task.ps1 — 注册「关机时自动清理」计划任务
  用法（管理员）：
    powershell -ExecutionPolicy Bypass -File install-task.ps1
    powershell -ExecutionPolicy Bypass -File install-task.ps1 -Uninstall
#>
param(
  [string]$Exe,
  [switch]$Uninstall
)

$ErrorActionPreference = 'Stop'
$TaskName = 'ShutdownCleanup'

if ($Uninstall) {
  $t = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
  if ($t) { Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false; Write-Host "[ok] 已移除计划任务 $TaskName" }
  else { Write-Host "[i] 计划任务 $TaskName 不存在" }
  exit 0
}

if (-not $Exe) {
  foreach ($cand in @((Join-Path $PSScriptRoot 'dist\ShutdownCleanup.exe'), (Join-Path $PSScriptRoot 'ShutdownCleanup.exe'))) {
    if (Test-Path -LiteralPath $cand) { $Exe = (Resolve-Path -LiteralPath $cand).Path; break }
  }
}
if (-not $Exe -or -not (Test-Path -LiteralPath $Exe)) { throw "找不到 ShutdownCleanup.exe，请先运行 build.cmd，或用 -Exe 指定路径。" }

$identity = [System.Security.Principal.WindowsIdentity]::GetCurrent()
$sid = $identity.User.Value
$user = $identity.Name
$exeEsc = [System.Security.SecurityElement]::Escape($Exe)

$xml = @"
<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo>
    <Description>关机时关闭拖慢关机的常驻程序（礼貌关闭失败则强杀进程树）。</Description>
    <Author>$user</Author>
  </RegistrationInfo>
  <Triggers>
    <EventTrigger>
      <Enabled>true</Enabled>
      <Subscription>&lt;QueryList&gt;&lt;Query Id="0" Path="System"&gt;&lt;Select Path="System"&gt;*[System[Provider[@Name='User32'] and EventID=1074]]&lt;/Select&gt;&lt;/Query&gt;&lt;/QueryList&gt;</Subscription>
    </EventTrigger>
  </Triggers>
  <Principals>
    <Principal id="Author">
      <UserId>$sid</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <ExecutionTimeLimit>PT20S</ExecutionTimeLimit>
    <Priority>7</Priority>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
  </Settings>
  <Actions Context="Author">
    <Exec>
      <Command>$exeEsc</Command>
      <Arguments>--quiet</Arguments>
    </Exec>
  </Actions>
</Task>
"@

$existing = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
try {
  if ($existing) { Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false }
  Register-ScheduledTask -TaskName $TaskName -Xml $xml -Force -ErrorAction Stop | Out-Null
} catch {
  Write-Host "[x] 注册失败：$($_.Exception.Message)"
  Write-Host "    注册计划任务需要管理员权限，请用「以管理员身份运行」重试 install-task.cmd。"
  exit 1
}

Write-Host "[ok] 已注册计划任务 $TaskName -> $Exe"
Get-ScheduledTask -TaskName $TaskName | Select-Object TaskName, State | Format-List
