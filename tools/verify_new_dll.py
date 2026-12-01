# -*- coding: utf-8 -*-
"""验证 alg 新构建 DLL 对 22 个缺失入口点的覆盖 + 11 个待部署 json 的方法核对。"""
import ctypes
import os
import json
import glob
import io
from ctypes import wintypes

kernel32 = ctypes.WinDLL('kernel32')
LoadLibraryExW = kernel32.LoadLibraryExW
LoadLibraryExW.argtypes = [wintypes.LPCWSTR, wintypes.HANDLE, wintypes.DWORD]
LoadLibraryExW.restype = wintypes.HMODULE
GetProcAddress = kernel32.GetProcAddress
GetProcAddress.argtypes = [ctypes.c_void_p, wintypes.LPCSTR]
GetProcAddress.restype = ctypes.c_void_p
FreeLibrary = kernel32.FreeLibrary
FreeLibrary.argtypes = [wintypes.HMODULE]

NEW = r'comdll/algo/alg/build/output/Release'


def strip_comments(s):
    out, i, n, ins = [], 0, len(s), False
    while i < n:
        c = s[i]
        if ins:
            out.append(c)
            if c == '\\' and i + 1 < n:
                out.append(s[i + 1]); i += 2; continue
            if c == '"':
                ins = False
            i += 1; continue
        if c == '"':
            ins = True; out.append(c); i += 1
        elif c == '/' and i + 1 < n and s[i + 1] == '/':
            while i < n and s[i] != '\n':
                i += 1
        elif c == '/' and i + 1 < n and s[i + 1] == '*':
            i += 2
            while i + 1 < n and not (s[i] == '*' and s[i + 1] == '/'):
                i += 1
            i += 2
        else:
            out.append(c); i += 1
    return ''.join(out)


print('=== 新 DLL 对 22 个缺失入口点的导出验证 ===')
ok = miss = 0
for jf in sorted(glob.glob('comdll/algo/alg/integration/comui/*.node.json')):
    base = os.path.basename(jf)
    deployed = os.path.exists(os.path.join('comdll/algo/alg/output', base))
    d = json.loads(strip_comments(io.open(jf, encoding='utf-8-sig').read()))
    nid = d.get('node', {}).get('id')
    asm = d.get('assembly')
    m = d.get('method')
    tag = '部署json缺(新)' if not deployed else '部署算子DLL缺入口'
    h = LoadLibraryExW(os.path.abspath(os.path.join(NEW, asm)), None, 1)
    if not h:
        print(f'  LOAD-FAIL {nid}'); miss += 1; continue
    hit = bool(GetProcAddress(h, m.encode('ascii')))
    FreeLibrary(h)
    ok += hit; miss += not hit
    print(f'  {"✓" if hit else "✗"} [{tag}] {nid} → {asm}!{m}')
print(f'\n新 DLL 导出覆盖: 存在 {ok} / 缺失 {miss}')
