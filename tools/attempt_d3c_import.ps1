# D3c 冒烟补充尝试：UIA InvokePattern 触发 import 按钮（D3b 实证可用的锁屏链路）+ WM_CHAR 填路径
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName System.Drawing
Add-Type @'
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class PM2 {
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
  [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
  [DllImport("user32.dll")] public static extern bool EnumChildWindows(IntPtr h, EnumProc cb, IntPtr l);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder t, int c);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder c, int m);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  public const uint CHAR = 0x0102, KEYDOWN = 0x0100, KEYUP = 0x0101;
  public static IntPtr FoundHwnd;
  public static IntPtr FindByTitlePrefix(uint pid, string prefix, string classNamePrefix) {
    FoundHwnd = IntPtr.Zero;
    EnumWindows((h, l) => {
      uint p; GetWindowThreadProcessId(h, out p);
      if (p == pid && IsWindowVisible(h)) {
        StringBuilder t = new StringBuilder(256); GetWindowText(h, t, 256);
        StringBuilder c = new StringBuilder(256); GetClassName(h, c, 256);
        if (t.ToString().StartsWith(prefix) && c.ToString().StartsWith(classNamePrefix)) { FoundHwnd = h; return false; }
      }
      return true;
    }, IntPtr.Zero);
    return FoundHwnd;
  }
  public static IntPtr FindChildEdit(IntPtr parent) {
    FoundHwnd = IntPtr.Zero;
    EnumChildWindows(parent, (h, l) => {
      StringBuilder c = new StringBuilder(256); GetClassName(h, c, 256);
      if (c.ToString() == "Edit") { FoundHwnd = h; return false; }
      return true;
    }, IntPtr.Zero);
    return FoundHwnd;
  }
}
'@
$fixture = 'D:\pmy\Com_UI\output\d3b_smoke.xyz'
$p = Get-Process ComUI.Host -ErrorAction SilentlyContinue | Where-Object MainWindowHandle -ne 0 | Select-Object -First 1
if (-not $p) { Write-Output 'FAIL: host not found'; exit 1 }
$win = [System.Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle)
$hwnd = $p.MainWindowHandle
$pid2 = [uint32]$p.Id
$wr = $win.Current.BoundingRectangle

# 定位 import 按钮：工具条按钮带（Y 100-140，宽 26-40）X 最小者（文件组最先——tool_groups 收编态）
$btnCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)
$import = $null
for ($try = 0; $try -lt 6 -and -not $import; $try++) {
  try {
    $btns = $win.FindAll([System.Windows.Automation.TreeScope]::Descendants, $btnCond)
    $best = $null; $bestX = [double]::MaxValue
    foreach ($b in $btns) {
      try {
        $r = $b.Current.BoundingRectangle
        if ($r.Y -gt 100 -and $r.Y -lt 140 -and $r.Width -ge 26 -and $r.Width -le 40 -and $r.Height -ge 20 -and $r.Height -le 34 -and $r.X -lt $bestX) { $best = $b; $bestX = $r.X }
      } catch { }
    }
    if ($best) { $import = $best }
  } catch { }
  if (-not $import) { Start-Sleep -Milliseconds 900 }
}
if (-not $import) { Write-Output 'FAIL: import button not located'; exit 1 }
Write-Output ("import rect: " + $import.Current.BoundingRectangle.ToString())

$dlgH = [IntPtr]::Zero
for ($round = 0; $round -lt 4 -and $dlgH -eq [IntPtr]::Zero; $round++) {
  try {
    $inv = $import.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
    $inv.Invoke()
    Write-Output ("invoke round " + $round + " sent")
  } catch { Write-Output ("invoke round " + $round + " EX: " + $_.Exception.Message) }
  $s = [System.Diagnostics.Stopwatch]::StartNew()
  while ($s.ElapsedMilliseconds -lt 6000 -and $dlgH -eq [IntPtr]::Zero) {
    $dlgH = [PM2]::FindByTitlePrefix($pid2, ([string][char]0x5BFC + [string][char]0x5165 + [string][char]0x70B9 + [string][char]0x4E91), '#32770')
    if ($dlgH -eq [IntPtr]::Zero) { Start-Sleep -Milliseconds 400 }
  }
}
if ($dlgH -eq [IntPtr]::Zero) { Write-Output 'FAIL: dialog never opened (InvokePattern not dispatching under lock screen)'; exit 2 }
Write-Output "dialog OPEN"
$editH = [PM2]::FindChildEdit($dlgH)
if ($editH -eq [IntPtr]::Zero) { Write-Output 'FAIL: edit not found'; exit 3 }
foreach ($ch in $fixture.ToCharArray()) { [PM2]::PostMessage($editH, 0x0102, [IntPtr]$ch, [IntPtr]::Zero); Start-Sleep -Milliseconds 35 }
Start-Sleep -Milliseconds 400
[PM2]::PostMessage($editH, 0x0100, [IntPtr]13, [IntPtr]::Zero); Start-Sleep -Milliseconds 60
[PM2]::PostMessage($editH, 0x0101, [IntPtr]13, [IntPtr]::Zero)
Write-Output "path typed + enter"

# 等状态栏 导入完成（UIA 只读——锁屏可用）
$needle = [string][char]0x5BFC + [string][char]0x5165 + [string][char]0x5B8C + [string][char]0x6210
$s = [System.Diagnostics.Stopwatch]::StartNew()
$last = $null
while ($s.ElapsedMilliseconds -lt 30000) {
  try {
    $allE = $win.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
    foreach ($e in $allE) {
      $n = $e.Current.Name
      if (-not $n -or $n.Length -le 6) { continue }
      $r = $e.Current.BoundingRectangle
      if ($r.Y -gt $wr.Bottom - 32 -and $r.X -lt $wr.X + $wr.Width * 0.75) { $last = $n }
    }
  } catch { }
  if ($last -and $last.Contains($needle)) { break }
  Start-Sleep -Milliseconds 500
}
Write-Output ("status=" + $last)
