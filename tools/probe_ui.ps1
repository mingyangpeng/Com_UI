[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
Add-Type -AssemblyName UIAutomationClient
$p = Get-Process ComUI.Host -ErrorAction SilentlyContinue | Where-Object MainWindowHandle -ne 0 | Select-Object -First 1
if (-not $p) { Write-Output "NO HOST"; exit 1 }
$root = [System.Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
$all = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
$lines = New-Object System.Collections.Generic.List[string]
foreach ($e in $all) {
  try {
    $ct = $e.Current.ControlType.ProgrammaticName
    $name = $e.Current.Name
    $r = $e.Current.BoundingRectangle
    if ($name -and $r.Width -gt 0 -and $r.Height -gt 0) {
      $lines.Add("$ct | $name | $([int]$r.X),$([int]$r.Y) $([int]$r.Width)x$([int]$r.Height)")
    }
  } catch {}
}
$lines | Out-File -FilePath "D:\pmy\Com_UI\output\ui_probe.txt" -Encoding utf8
Write-Output "probed $($all.Count) elements, wrote $($lines.Count) named"
