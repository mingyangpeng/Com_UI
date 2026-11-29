# D3c 锁屏只读探针：验证重构后代码的运行时渲染面（无输入注入，纯 UIA 读）
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
Add-Type -AssemblyName UIAutomationClient
$p = Get-Process ComUI.Host -ErrorAction SilentlyContinue | Where-Object MainWindowHandle -ne 0 | Select-Object -First 1
if (-not $p) { Write-Output 'FAIL: host not found'; exit 1 }
$win = [System.Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
$names = New-Object System.Collections.Generic.List[string]
for ($try = 0; $try -lt 4; $try++) {
  try {
    foreach ($e in $win.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)) {
      $n = $e.Current.Name
      if ($n) { $names.Add($n) }
    }
    break
  } catch { Start-Sleep -Milliseconds 800 }
}
function Has($s) { if ($names -contains $s) { 'PASS' } else { 'MISS' } }
$emptyState = [string][char]0x43 + 'trl' + [string][char]0x5DE6 + [string][char]0x952E + [string][char]0x6846 + [string][char]0x9009
Write-Output ("empty_state      : " + ($names | Where-Object { $_.StartsWith($emptyState) } | Select-Object -First 1) + "  <- Cloud3DView 空态（无实体分支）")
Write-Output ("stats_placeholder: " + (Has ([string][char]0x672A + [string][char]0x9009 + [string][char]0x4E2D + [string][char]0x70B9 + [string][char]0x4E91 + [string][char]0x5B9E + [string][char]0x4F53)) + "  <- 统计面板空实体分支")
Write-Output ("tree_placeholder : " + (Has ([string][char]0x672A + [string][char]0x9009 + [string][char]0x4E2D + [string][char]0x70B9 + [string][char]0x4E91)) + "  <- 数据树 RefreshDetail 空态")
Write-Output ("no_cloud_info    : " + (Has ([string][char]0x65E0)) + "  <- 点云信息栏空态")
$btnCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)
$cnt = 0
try {
  foreach ($b in $win.FindAll([System.Windows.Automation.TreeScope]::Descendants, $btnCond)) {
    $r = $b.Current.BoundingRectangle
    if ($r.Y -gt 100 -and $r.Y -lt 140 -and $r.Width -ge 26 -and $r.Width -le 40 -and $r.Height -ge 20 -and $r.Height -le 34) { $cnt++ }
  }
} catch { }
Write-Output ("toolbar_buttons  : " + $cnt + "  <- 工具条分组渲染（收编态=文件组最先）")
Write-Output ("plugins_counter  : " + ($names | Where-Object { $_.StartsWith(([string][char]0x55 + 'I ' + [string][char]0x63D2 + [string][char]0x4EF6)) } | Select-Object -First 1))
Write-Output ("total_uia_names  : " + $names.Count)
