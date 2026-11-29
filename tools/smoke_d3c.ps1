# -*- coding: utf-8 -*-
# D3c 单账本化冒烟（宿主实跑）：导入一云 → 删除一云 → 撤销恢复 → 变换一云，
# 全部走命令路径（RemoveEntityCmd/AddEntityCmd/TransformEntityCmd/ExtractSelectionCmd）→
# Document.Changed → DocumentRenderMapper → IRenderBridge 映射 → GlCloudRenderer。
# 证据 = 状态栏 UIA 断言（导入完成/已删除/已撤销/变换已应用）+ 逐阶段截图
# （output/smoke_d3c_*.png）+ 结果清单（output/smoke_d3c_results.txt）。
# 用法：powershell -ExecutionPolicy Bypass -File tools/smoke_d3c.ps1
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class FG {
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  [StructLayout(LayoutKind.Sequential)]
  public struct MOUSEINPUT { public int dx; public int dy; public uint mouseData; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }
  [StructLayout(LayoutKind.Sequential)]
  public struct KEYBDINPUT { public ushort wVk; public ushort wScan; public uint flags; public uint time; public IntPtr dwExtraInfo; }
  [StructLayout(LayoutKind.Explicit)]
  public struct INPUTU { [FieldOffset(0)] public uint type; [FieldOffset(8)] public MOUSEINPUT mi; [FieldOffset(8)] public KEYBDINPUT ki; }
  [DllImport("user32.dll")] public static extern uint SendInput(uint n, INPUTU[] inputs, int size);
  [DllImport("user32.dll")] public static extern int GetSystemMetrics(int nIndex);
  public const uint MOVE = 0x0001, ABSOLUTE = 0x8000, LEFTDOWN = 0x0002, LEFTUP = 0x0004;
  public static INPUTU AbsMove(int x, int y) {
    int w = GetSystemMetrics(0), h = GetSystemMetrics(1);
    INPUTU i = new INPUTU(); i.type = 0;
    i.mi.dx = (int)(x * 65535.0 / (w - 1)); i.mi.dy = (int)(y * 65535.0 / (h - 1));
    i.mi.dwFlags = MOVE | ABSOLUTE; return i;
  }
  public static INPUTU Btn(uint flags) { INPUTU i = new INPUTU(); i.type = 0; i.mi.dwFlags = flags; return i; }
  public static void Send(params INPUTU[] inputs) { SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(INPUTU))); }
  public static void Click(int x, int y) {
    Send(AbsMove(x, y)); System.Threading.Thread.Sleep(120);
    Send(Btn(LEFTDOWN)); System.Threading.Thread.Sleep(60);
    Send(Btn(LEFTUP)); System.Threading.Thread.Sleep(200);
  }
  public static bool Acquire(IntPtr h) {
    for (int i = 0; i < 4; i++) {
      SetForegroundWindow(h); System.Threading.Thread.Sleep(400);
      if (GetForegroundWindow() == h) return true;
      System.Threading.Thread.Sleep(500);
    }
    return false;
  }
}
'@

$fixture = 'D:\pmy\Com_UI\output\d3b_smoke.xyz'
$outDir = 'D:\pmy\Com_UI\output'
$results = Join-Path $outDir 'smoke_d3c_results.txt'
$lines = @()
$fail = $false

function Shot([string]$name) {
  for ($att = 0; $att -lt 2; $att++) {
    try {
      $w = [FG]::GetSystemMetrics(0); $h = [FG]::GetSystemMetrics(1)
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

$root = [System.Windows.Automation.AutomationElement]::RootElement

# ---- 等待主窗口 ----
$win = $null
$sw = [System.Diagnostics.Stopwatch]::StartNew()
while ($sw.ElapsedMilliseconds -lt 30000 -and -not $win) {
  $all = $root.FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition)
  foreach ($e in $all) { if ($e.Current.Name -like 'ComUI 显示平台*') { $win = $e; break } }
  if (-not $win) { Start-Sleep -Milliseconds 800 }
}
if (-not $win) { Write-Output 'FAIL: ComUI window not found'; exit 1 }
$p = Get-Process ComUI.Host | Where-Object MainWindowHandle -ne 0 | Select-Object -First 1
if (-not $p) { Write-Output 'FAIL: ComUI.Host process not found'; exit 1 }
[FG]::Acquire($p.MainWindowHandle) | Out-Null
Start-Sleep -Milliseconds 800
$wr = $win.Current.BoundingRectangle

function StatusTail {
  $allE = $null
  for ($att = 0; $att -lt 3; $att++) {
    try { $allE = $win.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition); break }
    catch { Start-Sleep -Milliseconds 400; $allE = $null }
  }
  if (-not $allE) { return $null }
  $w = $win.Current.BoundingRectangle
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
    Start-Sleep -Milliseconds 400
  }
  return $t
}

function Record([string]$name, [bool]$ok, [string]$detail) {
  $script:lines += ("{0} {1} :: {2}" -f ($(if ($ok) { 'PASS' } else { 'FAIL' })), $name, $detail)
  Write-Output ("{0} {1} :: {2}" -f ($(if ($ok) { 'PASS' } else { 'FAIL' })), $name, $detail)
  if (-not $ok) { $script:fail = $true }
}

function Find-ByName([string]$name, [int]$timeoutMs, [bool]$prefix) {
  $s = [System.Diagnostics.Stopwatch]::StartNew()
  while ($s.ElapsedMilliseconds -lt $timeoutMs) {
    try {
      $allE = $win.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
      foreach ($e in $allE) {
        $n = $e.Current.Name
        if ($prefix) { if ($n -and $n.StartsWith($name)) { return $e } }
        else { if ($n -eq $name) { return $e } }
      }
    } catch { Start-Sleep -Milliseconds 300 }
    Start-Sleep -Milliseconds 300
  }
  return $null
}

function Test-FileDlgOpen {
  try {
    foreach ($w2 in $root.FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition)) {
      if ($w2.Current.ClassName -eq '#32770') { return $true }
    }
  } catch { return $true }   # UIA 抖动=按"可能仍开着"处理（调用方继续轮询）
  return $false
}

try {
  # ---- 1. 插件计数（UI 插件 5） ----
  $cnt = $null
  foreach ($e in $win.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)) {
    $n = $e.Current.Name
    if ($n -and $n.StartsWith('UI 插件')) { $cnt = $n; break }
  }
  Record 'plugins' ($cnt -and $cnt.Contains('插件 5')) ("counter=" + $cnt)
  Shot '1_plugins'

  # ---- 2. 导入一云（Ctrl+O → 文件对话框 → 回车）——非命令路径（SetCloud）供能对照 ----
  [System.Windows.Forms.SendKeys]::SendWait('^o')
  Start-Sleep -Milliseconds 1800
  [System.Windows.Forms.SendKeys]::SendWait($fixture)
  Start-Sleep -Milliseconds 500
  [System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
  # 等文件对话框关闭（模态期间不做主窗口 UIA 遍历——Avalonia UIA 在模态下遍历会抛）
  $s = [System.Diagnostics.Stopwatch]::StartNew()
  while ($s.ElapsedMilliseconds -lt 20000 -and (Test-FileDlgOpen)) { Start-Sleep -Milliseconds 500 }
  $t = Wait-Status '导入完成' 15000
  Record 'import' ($t -and $t.Contains('导入完成') -and $t.Contains('500')) ("status=" + $t)
  Start-Sleep -Milliseconds 2500   # 渐进上传完成
  Shot '2_imported'

  # ---- 3. 数据树：切 3D 点云 Tab → 选中实体 ----
  $tab = Find-ByName '3D 点云' 8000 $false
  if ($tab) {
    $r = $tab.Current.BoundingRectangle
    [FG]::Click([int]($r.X + $r.Width / 2), [int]($r.Y + $r.Height / 2))
    Start-Sleep -Milliseconds 600
  }
  $item = Find-ByName 'd3b_smoke' 8000 $false
  Record 'tree_item' ($null -ne $item) ("found=" + ($null -ne $item))
  if ($item) {
    $r = $item.Current.BoundingRectangle
    [FG]::Click([int]($r.X + $r.Width / 2), [int]($r.Y + $r.Height / 2))
    Start-Sleep -Milliseconds 600
  }

  # ---- 4. 删除一云（Del → 确认对话框「删除」）——RemoveEntityCmd→Changed(Removed)→RemoveVisual ----
  [System.Windows.Forms.SendKeys]::SendWait('{DEL}')
  Start-Sleep -Milliseconds 1200
  $delBtn = $null
  $allW = $root.FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition)
  foreach ($w2 in $allW) {
    if ($w2.Current.Name -eq '删除确认') {
      foreach ($e2 in $w2.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)) {
        if ($e2.Current.Name -eq '删除') { $delBtn = $e2; break }
      }
      break
    }
  }
  if ($delBtn) {
    $r = $delBtn.Current.BoundingRectangle
    [FG]::Click([int]($r.X + $r.Width / 2), [int]($r.Y + $r.Height / 2))
  }
  $t = Wait-Status '已删除' 10000
  Record 'remove' ($t -and $t.Contains('已删除')) ("status=" + $t)
  Shot '3_deleted'

  # ---- 5. 撤销（Ctrl+Z）——RemoveEntityCmd.Undo→Changed(Added)→UploadFrame 撤销恢复渲染链 ----
  [System.Windows.Forms.SendKeys]::SendWait('^z')
  $t = Wait-Status '已撤销' 10000
  Record 'undo_restore' ($t -and $t.Contains('已撤销')) ("status=" + $t)
  Start-Sleep -Milliseconds 2000   # 恢复路径渐进上传
  # ---- 5b. 树面板跟随断言（D3c 收编①）：Undo(Removed→Added) 后树行须重新出现（CloudsChanged 广播供能） ----
  $itemBack = Find-ByName 'd3b_smoke' 8000 $false
  Record 'tree_follow_after_undo' ($null -ne $itemBack) ("tree_row_restored=" + ($null -ne $itemBack))
  Shot '4_undo_restored'

  # ---- 6. 变换一云（视口聚焦 → T → 对话框平移 X=1 → 执行）——TransformEntityCmd→Changed(Transformed)→ApplyTransform ----
  [FG]::Click([int]($wr.X + $wr.Width * 0.62), [int]($wr.Y + $wr.Height * 0.42))
  Start-Sleep -Milliseconds 500
  [System.Windows.Forms.SendKeys]::SendWait('t')
  Start-Sleep -Milliseconds 1500
  $dlg = $null
  foreach ($w2 in $root.FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition)) {
    if ($w2.Current.Name -like '工具 · 变换*') { $dlg = $w2; break }
  }
  Record 'transform_dialog' ($null -ne $dlg) ("found=" + ($null -ne $dlg))
  if ($dlg) {
    $edits = @()
    foreach ($e2 in $dlg.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)) {
      if ($e2.Current.ControlType -eq [System.Windows.Automation.ControlType]::Edit) { $edits += $e2 }
    }
    if ($edits.Count -gt 0) {
      $edits[0].SetFocus()
      Start-Sleep -Milliseconds 300
      [System.Windows.Forms.SendKeys]::SendWait('^a')
      Start-Sleep -Milliseconds 150
      [System.Windows.Forms.SendKeys]::SendWait('1')
      Start-Sleep -Milliseconds 300
    }
    $okBtn = $null
    foreach ($e2 in $dlg.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)) {
      if ($e2.Current.Name -eq '执行') { $okBtn = $e2; break }
    }
    if ($okBtn) {
      $r = $okBtn.Current.BoundingRectangle
      [FG]::Click([int]($r.X + $r.Width / 2), [int]($r.Y + $r.Height / 2))
    }
    $t = Wait-Status '变换已应用' 10000
    Record 'transform' ($t -and $t.Contains('变换已应用') -and $t.Contains('平移 (1.000')) ("status=" + $t)
  }
  Start-Sleep -Milliseconds 800
  Shot '5_transformed'
}
catch {
  Record 'exception' $false ($_.Exception.Message)
  Shot 'exception'
}

$lines | Out-File -FilePath $results -Encoding utf8
Write-Output ("results -> " + $results)
if ($fail) { exit 1 } else { exit 0 }
