param([string]$menu = "文件", [string]$item = "设置")
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
Add-Type -AssemblyName UIAutomationClient
$p = Get-Process ComUI.Host -ErrorAction SilentlyContinue | Where-Object MainWindowHandle -ne 0 | Select-Object -First 1
if (-not $p) { Write-Output "NO HOST"; exit 1 }
$root = [System.Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)

# 找顶层菜单
$menuCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, $menu)
$menuEl = $root.FindFirst([System.Windows.Automation.TreeScope]::Children, $menuCond)
if (-not $menuEl) { Write-Output "MENU NOT FOUND: $menu"; exit 1 }
Write-Output "found menu: $menu"

# ExpandCollapse 展开菜单
try {
  $ec = $menuEl.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
  $ec.Expand()
  Start-Sleep -Milliseconds 400
  Write-Output "expanded"
} catch { Write-Output "expand failed: $_" }

# 在整个桌面的后代里找目标菜单项（弹层属于桌面，不属于主窗口）
$desktop = [System.Windows.Automation.AutomationElement]::RootElement
$itemCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, $item)
$all = $desktop.FindAll([System.Windows.Automation.TreeScope]::Descendants, $itemCond)
$found = $null
foreach ($e in $all) {
  if ($e.Current.ControlType.ProgrammaticName -eq "ControlType.MenuItem") { $found = $e; break }
}
if (-not $found) { Write-Output "ITEM NOT FOUND: $item"; exit 1 }
$r = $found.Current.BoundingRectangle
Write-Output "found item: $item at $([int]$r.X),$([int]$r.Y)"

# Invoke
try {
  $inv = $found.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
  $inv.Invoke()
  Write-Output "invoked"
} catch {
  Write-Output "invoke failed, trying click: $_"
  Add-Type -AssemblyName System.Windows.Forms
  [System.Windows.Forms.Cursor]::Position = New-Object System.Drawing.Point([int]($r.X + $r.Width/2), [int]($r.Y + $r.Height/2))
}
