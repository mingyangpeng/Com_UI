# -*- coding: utf-8 -*-
"""决定性导出探测：LoadLibraryEx(DONT_RESOLVE_DLL_REFERENCES) + GetProcAddress。
免依赖映射（不需要 PCL/opencv 可加载），直接查导出表。"""
import ctypes
import json
import glob
import io
import os
from ctypes import wintypes

kernel32 = ctypes.WinDLL('kernel32', use_last_error=True)
LoadLibraryExW = kernel32.LoadLibraryExW
LoadLibraryExW.argtypes = [wintypes.LPCWSTR, wintypes.HANDLE, wintypes.DWORD]
LoadLibraryExW.restype = wintypes.HMODULE
GetProcAddress = kernel32.GetProcAddress
GetProcAddress.argtypes = [ctypes.c_void_p, wintypes.LPCSTR]
GetProcAddress.restype = ctypes.c_void_p
FreeLibrary = kernel32.FreeLibrary
FreeLibrary.argtypes = [wintypes.HMODULE]
DONT_RESOLVE = 0x00000001

ALG = r'comdll/algo/AlgProject'


def probe(dll_path, methods):
    h = LoadLibraryExW(os.path.abspath(dll_path), None, DONT_RESOLVE)
    if not h:
        err = ctypes.get_last_error()
        return {'LOAD-FAIL': f'WinError {err}'}
    res = {}
    for m in methods:
        p = GetProcAddress(h, m.encode('ascii'))
        res[m] = bool(p)
    FreeLibrary(h)
    return res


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


# 1) 对照组：11 个注册失败的 method（预期 MISS）
fail_ids = ['alg.image2d.denoise_nlmeans', 'alg.image2d.filter2d', 'alg.image2d.fit_circle_ex',
            'alg.image2d.fit_circle_robust', 'alg.image2d.hough_circles_roi', 'alg.image2d.hough_lines_proi',
            'alg.image2d.laplacian', 'alg.point3d.knn_search', 'alg.point3d.radius_search',
            'alg.point3d.save_cloud_ex', 'alg.point3d.thickness_map']
print('=== 对照组：11 个注册失败的 method（预期全部 ✗）===')
for fid in fail_ids:
    f = os.path.join(ALG, fid.split('.', 2)[2].replace('.', '_') + '.node.json')
    # 文件名不统一，改用全量扫描匹配 id
    methods = {}
    for jf in glob.glob(os.path.join(ALG, '*.node.json')):
        d = json.loads(strip_comments(io.open(jf, encoding='utf-8-sig').read()))
        if d.get('node', {}).get('id') == fid:
            methods[d.get('method')] = d.get('assembly')
    for m, asm in methods.items():
        r = probe(os.path.join(ALG, asm), [m])
        flag = r.get(m)
        print(f'  {"✓" if flag else "✗"} {fid} → {asm}!{m}  {r if "LOAD-FAIL" in r else ""}')

# 2) 11 个未部署新算子的 method（验证 DLL 是否已支持）
print('\n=== 11 个未部署新算子的 method（决定能否直接部署 json）===')
cnt_ok = cnt_miss = 0
for jf in glob.glob('comdll/algo/alg/integration/comui/*.node.json'):
    base = os.path.basename(jf)
    if os.path.exists(os.path.join(ALG, base)):
        continue
    d = json.loads(strip_comments(io.open(jf, encoding='utf-8-sig').read()))
    nid = d.get('node', {}).get('id')
    asm = d.get('assembly')
    m = d.get('method')
    r = probe(os.path.join(ALG, asm), [m])
    if 'LOAD-FAIL' in r:
        print(f'  ? {nid} → {asm}: {r["LOAD-FAIL"]}')
        continue
    hit = r.get(m, False)
    cnt_ok += hit; cnt_miss += not hit
    print(f'  {"✓已支持" if hit else "✗DLL缺"} {nid} → {asm}!{m}')
print(f'\n小结: DLL 已支持 {cnt_ok} / 缺失 {cnt_miss}')
