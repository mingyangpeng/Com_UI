# -*- coding: utf-8 -*-
# D3c 单账本化冒烟（锁屏兼容·v3 纯消息版）：UIA 只做 RECT 发现（稳定），全部交互走
# PostMessage（WM_LBUTTONDOWN/UP 客户区点击 + WM_CHAR/KEYDOWN 按键——消息投递，非输入注入，
# 不经前台输入队列，锁屏下可达）。UIA InvokePattern 在锁屏会话中偶发停止分派，v3 弃用。
# 前置：config/tool_groups.json 收编 ["文件","处理"]（合并序=文件组最先）→ 带 import(0)/export(1)/transform(2)。
# 流程：导入一云 → 树选中（行点击）→ 删除一云（树🗑→确认框删除）→ 变换一云（对话框平移 X=1 → 执行）。
# 证据 = 状态栏 UIA 断言 + 截图（output/smoke_d3c_*.png）+ 结果清单（output/smoke_d3c_results.txt）。
# 用法：powershell -ExecutionPolicy Bypass -File tools/smoke_d3c_uia.ps1
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName System.Drawing

Add-Type @'
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class PM {
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
  [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern int GetSystemMetrics(int nIndex);
  [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
  [DllImport("user32.dll")] public static extern bool EnumChildWindows(IntPtr h, EnumProc cb, IntPtr l);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder t, int c);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder c, int m);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  public struct RECT { public int L, T, R, B; }
  public const uint LBDOWN = 0x0201, LBUP = 0x0202;
  public const uint KEYDOWN = 0x0100, KEYUP = 0x0101, CHAR = 0x0102;
  public static IntPtr FoundHwnd;
  public static void Click(IntPtr hwnd, int clientX, int clientY) {
    IntPtr lp = (IntPtr)((clientY << 16) | (clientX & 0xFFFF));
    PostMessage(hwnd, LBDOWN, (IntPtr)1, lp);
    System.Threading.Thread.Sleep(120);
    PostMessage(hwnd, LBUP, IntPtr.Zero, lp);
    System.Threading.Thread.Sleep(450);
  }
  public static void TypeChar(IntPtr hwnd, char c) { PostMessage(hwnd, CHAR, (IntPtr)c, IntPtr.Zero); System.Threading.Thread.Sleep(40); }
  public static void KeyTap(IntPtr hwnd, ushort vk) {
    PostMessage(hwnd, KEYDOWN, (IntPtr)vk, IntPtr.Zero); System.Threading.Thread.Sleep(50);
    PostMessage(hwnd, KEYUP, (IntPtr)vk, IntPtr.Zero); System.Threading.Thread.Sleep(200);
  }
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
$outDir = 'D:\pmy\Com_UI\output'
$results = Join-Path $outDir 'smoke_d3c_results.txt'
$script:lines = New-Object System.Collections.Generic.List[string]
$script:fail = $false

function Shot([string]$name) {
  for ($att = 0; $att -lt 2; $att++) {
    try {
      $w = [PM]::GetSystemMetrics(0); $h = [PM]::GetSystemMetrics(1)
      $bmp = New-Object System.Drawing.Bitmap($w, $h)
      $g = [System.Drawing.Graphics]::FromImage($bmp)
      $g.CopyFromScreen(0, 0, 0, 0, (New-Object System.Drawing.Size($w, $h)))
      $g.Dispose()
      $path = Join-Path $outDir ("smoke_d3c_" + $name + ".png")
      $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
      $bmp.Dispose()
      Write-Output ("saved " + $path)
      return
    } catch { Start-Sleep -Milliseconds 600 }
  }
  Write-Output ("shot FAILED: " + $name)
}

function Record([string]$name, [bool]$ok, [string]$detail) {
  $tag = 'FAIL'; if ($ok) { $tag = 'PASS' }
  $line = ("{0} {1} :: {2}" -f $tag, $name, $detail)
  $script:lines.Add($line)
  Write-Output $line
  if (-not $ok) { $script:fail = $true }
}

# UIA 元素矩形 → 所属 hwnd 客户区坐标 PostMessage 点击
function Click-ElementRect($e, [IntPtr]$targetHwnd, [string]$what) {
  $r = $e.Current.BoundingRectangle
  $twr = [System.Windows.Automation.AutomationElement]::FromHandle($targetHwnd).Current.BoundingRectangle
  $tcr = New-Object PM+RECT
  [PM]::GetClientRect($targetHwnd, [ref]$tcr) | Out-Null
  $tox = [int](($twr.Width - ($tcr.R - $tcr.L)) / 2)
  $toy = [int](($twr.Height - ($tcr.B - $tcr.T)) / 2)
  $cx = [int]($r.X + $r.Width / 2 - $twr.X - $tox)
  $cy = [int]($r.Y + $r.Height / 2 - $twr.Y - $toy)
  Write-Output ("click " + $what + " client(" + $cx + "," + $cy + ") hwnd=" + $targetHwnd)
  [PM]::Click($targetHwnd, $cx, $cy)
}

function StatusTail {
  $allE = $null
  for ($att = 0; $att -lt 6; $att++) {
    try { $allE = $script:win.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition); break }
    catch { Start-Sleep -Milliseconds 600 }
  }
  if (-not $allE) { return $null }
  $w = $script:win.Current.BoundingRectangle
  $script:last = $null
  foreach ($e in $allE) {
    $n = $e.Current.Name
    if (-not $n -or $n.Length -le 6) { continue }
    $r = $e.Current.BoundingRectangle
    if ($r.Y -gt $w.Bottom - 32 -and $r.X -lt $w.X + $w.Width * 0.75) { $script:last = $n }
  }
  return $script:last
}

function Wait-Status([string]$needle, [int]$timeoutMs) {
  $s = [System.Diagnostics.Stopwatch]::StartNew()
  $t = $null
  while ($s.ElapsedMilliseconds -lt $timeoutMs) {
    $t = StatusTail
    if ($t -and $t.Contains($needle)) { return $t }
    Start-Sleep -Milliseconds 500
  }
  return $t
}

# ---- 等主窗口（FromHandle，绕过 root 枚举不稳定）----
$root = [System.Windows.Automation.AutomationElement]::RootElement
$script:win = $null
$sw = [System.Diagnostics.Stopwatch]::StartNew()
$p = $null
while ($sw.ElapsedMilliseconds -lt 30000 -and -not $script:win) {
  $p = Get-Process ComUI.Host -ErrorAction SilentlyContinue | Where-Object MainWindowHandle -ne 0 | Select-Object -First 1
  if ($p) {
    try { $script:win = [System.Windows.Automation.AutomationElement]::FromHandle($p.MainWindowHandle) } catch { $script:win = $null }
  }
  if (-not $script:win) { Start-Sleep -Milliseconds 800 }
}
if (-not $script:win) { Write-Output 'FAIL: window not found (FromHandle)'; exit 1 }
$hwnd = $p.MainWindowHandle
$pid2 = [uint32]$p.Id
$wr = $script:win.Current.BoundingRectangle
$cr = New-Object PM+RECT
[PM]::GetClientRect($hwnd, [ref]$cr) | Out-Null
$offX = [int](($wr.Width - ($cr.R - $cr.L)) / 2)
$offY = [int](($wr.Height - ($cr.B - $cr.T)) / 2)
Write-Output ("client-offset=($offX,$offY)")

# ---- 1. 插件计数 ----
$cnt = $null
for ($try = 0; $try -lt 4 -and -not $cnt; $try++) {
  try {
    foreach ($e in $script:win.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)) {
      $n = $e.Current.Name
      if ($n -and $n.StartsWith('UI 插件')) { $cnt = $n; break }
    }
  } catch { }
  if (-not $cnt) { Start-Sleep -Milliseconds 800 }
}
Record 'plugins' ($cnt -and $cnt.Contains('插件 5')) ("counter=" + $cnt)
Shot '1_plugins'

# ---- 工具条按钮带 + 树工具条（UIA 只取矩形）----
$btnCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)
$btns = $null
$importRect = $null; $xformRect = $null; $trashRect = $null
for ($try = 0; $try -lt 5; $try++) {
  try { $btns = $script:win.FindAll([System.Windows.Automation.TreeScope]::Descendants, $btnCond) } catch { $btns = $null }
  if ($btns) {
    $band = New-Object System.Collections.Generic.List[object]
    foreach ($b in $btns) {
      try {
        $r = $b.Current.BoundingRectangle
        if ($r.Y -gt 100 -and $r.Y -lt 140 -and $r.Width -ge 26 -and $r.Width -le 40 -and $r.Height -ge 20 -and $r.Height -le 34) { $band.Add(@($b, $r)) }
      } catch { }
    }
    $sorted = $band | Sort-Object { $_[1].X }
    $n = ($sorted | Measure-Object).Count
    Write-Output ("toolbar-band try=" + $try + " count=" + $n)
    if ($n -ge 3) {
      $importRect = $sorted[0][1]; $xformRect = $sorted[2][1]
      $checkBtn = $null
      foreach ($b in $btns) { try { if ($b.Current.Name -eq [string][char]0x2611) { $checkBtn = $b; break } } catch { } }
      if ($checkBtn) {
        $rc = $checkBtn.Current.BoundingRectangle
        foreach ($b in $btns) {
          try {
            $r = $b.Current.BoundingRectangle
            if ([Math]::Abs($r.Y - $rc.Y) -lt 8 -and $r.X -gt ($rc.X + 60) -and $r.X -lt ($rc.X + 110)) { $trashRect = $r; break }
          } catch { }
        }
      }
      break
    }
  }
  Start-Sleep -Milliseconds 1500
}

# ---- 2. 导入一云：PostMessage 点击 import → #32770 → Edit WM_CHAR → 回车 ----
$importDone = $false
if ($importRect) {
  $icx = [int]($importRect.X + $importRect.Width / 2 - $wr.X - $offX)
  $icy = [int]($importRect.Y + $importRect.Height / 2 - $wr.Y - $offY)
  [PM]::Click($hwnd, $icx, $icy)
  $dlgH = [IntPtr]::Zero
  $s = [System.Diagnostics.Stopwatch]::StartNew()
  while ($s.ElapsedMilliseconds -lt 10000 -and $dlgH -eq [IntPtr]::Zero) {
    $dlgH = [PM]::FindByTitlePrefix($pid2, '导入点云', '#32770')
    if ($dlgH -eq [IntPtr]::Zero) { Start-Sleep -Milliseconds 500 }
  }
  if ($dlgH -eq [IntPtr]::Zero) { [PM]::Click($hwnd, $icx, $icy); Start-Sleep -Milliseconds 2000 }
  while ($s.ElapsedMilliseconds -lt 20000 -and $dlgH -eq [IntPtr]::Zero) {
    $dlgH = [PM]::FindByTitlePrefix($pid2, '导入点云', '#32770')
    if ($dlgH -eq [IntPtr]::Zero) { Start-Sleep -Milliseconds 500 }
  }
  Record 'file_dialog_open' ($dlgH -ne [IntPtr]::Zero) ("found=" + ($dlgH -ne [IntPtr]::Zero))
  if ($dlgH -ne [IntPtr]::Zero) {
    $editH = [PM]::FindChildEdit($dlgH)
    $set = ($editH -ne [IntPtr]::Zero)
    if ($set) {
      foreach ($ch in $fixture.ToCharArray()) { [PM]::TypeChar($editH, $ch) }
      Start-Sleep -Milliseconds 400
      [PM]::KeyTap($editH, 0x0D)
    }
    Record 'file_path_set' $set ("editH-found=" + $set)
    $s = [System.Diagnostics.Stopwatch]::StartNew()
    while ($s.ElapsedMilliseconds -lt 15000) {
      if ([PM]::FindByTitlePrefix($pid2, '导入点云', '#32770') -eq [IntPtr]::Zero) { break }
      Start-Sleep -Milliseconds 400
    }
    $t = Wait-Status '导入完成' 30000
    $importDone = ($t -and $t.Contains('导入完成'))
    Record 'import' $importDone ("status=" + $t)
    Start-Sleep -Milliseconds 2500
  }
  Shot '2_imported'
} else { Record 'import' $false 'toolbar rects not located' }

# ---- 3. 树选中（行名文本左区元素 → PostMessage 点击）----
if ($importDone) {
  $item = $null
  $s = [System.Diagnostics.Stopwatch]::StartNew()
  while ($s.ElapsedMilliseconds -lt 20000 -and -not $item) {
    try {
      foreach ($e2 in $script:win.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)) {
        if ($e2.Current.Name -eq 'd3b_smoke') {
          $rr = $e2.Current.BoundingRectangle
          if ($rr.X -lt $wr.X + $wr.Width * 0.3) { $item = $e2; break }
        }
      }
    } catch { }
    if (-not $item) { Start-Sleep -Milliseconds 500 }
  }
  Record 'tree_row_found' ($null -ne $item) ("found=" + ($null -ne $item))
  if ($item) { Click-ElementRect $item $hwnd 'tree-row' }

  # ---- 4. 删除一云：PostMessage 点击 🗑 → 确认框删除按钮 ----
  if ($trashRect) {
    $tcx = [int]($trashRect.X + $trashRect.Width / 2 - $wr.X - $offX)
    $tcy = [int]($trashRect.Y + $trashRect.Height / 2 - $wr.Y - $offY)
    [PM]::Click($hwnd, $tcx, $tcy)
    $delH = [IntPtr]::Zero
    $s = [System.Diagnostics.Stopwatch]::StartNew()
    while ($s.ElapsedMilliseconds -lt 10000 -and $delH -eq [IntPtr]::Zero) {
      $delH = [PM]::FindByTitlePrefix($pid2, ([string][char]0x5220 + [string][char]0x9664 + [string][char]0x786E + [string][char]0x8BA4), 'Avalonia')
      if ($delH -eq [IntPtr]::Zero) { Start-Sleep -Milliseconds 400 }
    }
    Record 'confirm_dialog' ($delH -ne [IntPtr]::Zero) ("found=" + ($delH -ne [IntPtr]::Zero))
    if ($delH -ne [IntPtr]::Zero) {
      $delEl = [System.Windows.Automation.AutomationElement]::FromHandle($delH)
      $delBtn = $null
      $delName = [string][char]0x5220 + [string][char]0x9664
      for ($try2 = 0; $try2 -lt 5 -and -not $delBtn; $try2++) {
        try {
          foreach ($e3 in $delEl.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)) {
            if ($e3.Current.Name -eq $delName -and $e3.Current.ControlType -eq [System.Windows.Automation.ControlType]::Button) { $delBtn = $e3; break }
          }
        } catch { }
        if (-not $delBtn) { Start-Sleep -Milliseconds 500 }
      }
      if ($delBtn) { Click-ElementRect $delBtn $delH 'confirm-delete' }
      $delMsg = [string][char]0x5DF2 + [string][char]0x5220 + [string][char]0x9664
      $t = Wait-Status $delMsg 15000
      Record 'remove' ($t -and $t.Contains($delMsg)) ("status=" + $t)
      Start-Sleep -Milliseconds 1200
      # ---- 4b. 树面板跟随断言（D3c 收编①事件链）：删除后树行须消失（CloudsChanged←Changed(Removed) 广播） ----
      $gone = $true
      for ($try3 = 0; $try3 -lt 5; $try3++) {
        $found3 = $false
        try {
          foreach ($e4 in $script:win.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)) {
            if ($e4.Current.Name -eq 'd3b_smoke') {
              $rr4 = $e4.Current.BoundingRectangle
              if ($rr4.X -lt $wr.X + $wr.Width * 0.3) { $found3 = $true; break }
            }
          }
        } catch { }
        if ($found3) { $gone = $false; break }
        Start-Sleep -Milliseconds 400
      }
      Record 'tree_row_gone_after_delete' $gone ("row_removed_from_tree=" + $gone)
    } else { Record 'remove' $false 'confirm dialog not found' }
  } else { Record 'remove' $false 'trash rect not located' }
} else { Record 'tree_row_found' $false 'skipped (import failed)'; Record 'remove' $false 'skipped (import failed)' }
Shot '3_deleted'

# ---- 5. 变换一云：PostMessage 点击 transform → 对话框 Edit0=1 → 执行 ----
if ($xformRect) {
  $xcx = [int]($xformRect.X + $xformRect.Width / 2 - $wr.X - $offX)
  $xcy = [int]($xformRect.Y + $xformRect.Height / 2 - $wr.Y - $offY)
  [PM]::Click($hwnd, $xcx, $xcy)
  $dlg2H = [IntPtr]::Zero
  $s = [System.Diagnostics.Stopwatch]::StartNew()
  while ($s.ElapsedMilliseconds -lt 12000 -and $dlg2H -eq [IntPtr]::Zero) {
    $dlg2H = [PM]::FindByTitlePrefix($pid2, ([string][char]0x5DE5 + [string][char]0x5177 + ' · ' + [string][char]0x53D8 + [string][char]0x6362), 'Avalonia')
    if ($dlg2H -eq [IntPtr]::Zero) { Start-Sleep -Milliseconds 400 }
  }
  Record 'transform_dialog' ($dlg2H -ne [IntPtr]::Zero) ("found=" + ($dlg2H -ne [IntPtr]::Zero))
  if ($dlg2H -ne [IntPtr]::Zero) {
    $dlg2 = [System.Windows.Automation.AutomationElement]::FromHandle($dlg2H)
    $edit2 = $null
    for ($try2 = 0; $try2 -lt 5 -and -not $edit2; $try2++) {
      try {
        foreach ($e3 in $dlg2.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)) {
          if ($e3.Current.ControlType -eq [System.Windows.Automation.ControlType]::Edit) { $edit2 = $e3; break }
        }
      } catch { }
      if (-not $edit2) { Start-Sleep -Milliseconds 500 }
    }
    if ($edit2) { Click-ElementRect $edit2 $dlg2H 'transform-edit' }
    Start-Sleep -Milliseconds 200
    [PM]::KeyTap($dlg2H, 0x23)
    [PM]::KeyTap($dlg2H, 0x08)
    [PM]::TypeChar($dlg2H, '1')
    Record 'transform_value_set' ($null -ne $edit2) ("edit-found=" + ($null -ne $edit2))
    $okBtn = $null
    $okName = [string][char]0x6267 + [string][char]0x884C
    for ($try2 = 0; $try2 -lt 5 -and -not $okBtn; $try2++) {
      try {
        foreach ($e3 in $dlg2.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)) {
          if ($e3.Current.Name -eq $okName) { $okBtn = $e3; break }
        }
      } catch { }
      if (-not $okBtn) { Start-Sleep -Milliseconds 500 }
    }
    if ($okBtn) { Click-ElementRect $okBtn $dlg2H 'dialog-execute' }
    $xfMsg = [string][char]0x53D8 + [string][char]0x6362 + [string][char]0x5DF2 + [string][char]0x5E94 + [string][char]0x7528
    $t = Wait-Status $xfMsg 15000
    $flatMsg = '平移 (1.000'
    Record 'transform' ($t -and $t.Contains($flatMsg)) ("status=" + $t)
  }
  Shot '5_transformed'
} else { Record 'transform' $false 'transform rect not located' }

$script:lines | Out-File -FilePath $results -Encoding utf8
Write-Output ("results -> " + $results)
if ($script:fail) { exit 1 } else { exit 0 }
