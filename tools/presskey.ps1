param([int]$hwnd = 0, [int]$vk = 27)
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class KB2 {
  [StructLayout(LayoutKind.Explicit)] public struct INPUT {
    [FieldOffset(0)] public uint type;
    [FieldOffset(8)] public ushort wVk;
    [FieldOffset(12)] public uint dwFlags;
    [FieldOffset(16)] public uint time;
    [FieldOffset(20)] public IntPtr dwExtraInfo;
  }
  [DllImport("user32.dll")] public static extern uint SendInput(uint n, INPUT[] inputs, int size);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  public static INPUT K(ushort vk, uint flags) { INPUT i = new INPUT(); i.type = 1; i.wVk = vk; i.dwFlags = flags; return i; }
}
"@
$target = [IntPtr]$hwnd
[KB2]::SetForegroundWindow($target) | Out-Null
Start-Sleep -Milliseconds 100
$inputs = New-Object 'KB2+INPUT[]' 2
$inputs[0] = [KB2]::K([uint16]$vk, 0)
$inputs[1] = [KB2]::K([uint16]$vk, 2)
$size = [System.Runtime.InteropServices.Marshal]::SizeOf([type]'KB2+INPUT')
$r = [KB2]::SendInput(2, $inputs, $size)
Write-Output "key vk=$vk sent=$r size=$size"
