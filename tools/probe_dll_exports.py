# -*- coding: utf-8 -*-
"""权威 DLL 导出探测：ctypes 真加载 + GetProcAddress 逐方法验证。"""
import ctypes
import os
import json
import glob
import io

ALG = r'comdll/algo/alg/output'
os.add_dll_directory(os.path.abspath(ALG))
os.add_dll_directory(os.path.abspath(r'comdll/algo/alg/output'))

def exports_ok(dll_path, methods):
    try:
        dll = ctypes.WinDLL(os.path.abspath(dll_path), winmode=0)
    except OSError as ex:
        return ('LOAD-FAIL', str(ex)[:120])
    missing = []
    found = []
    for m in methods:
        try:
            getattr(dll, m)
            found.append(m)
        except AttributeError:
            missing.append(m)
    return ('OK', {'found': found, 'missing': missing})

# 1) 已知能注册的方法（对照组，验证探测方法本身）
known = ['Point3DAlg_ComuiKnnSearch', 'Point3DAlg_ComuiVoxelDownsample', 'Point3DAlg_ComuiFilterCloud']
st, info = exports_ok(os.path.join(ALG, 'Point3DAlg.dll'), known)
print('对照组（已知应存在）:', st, info)

# 2) 11 个新算子的 method（从源 json 提取）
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

new_ops = {}
for f in glob.glob('comdll/algo/alg/integration/comui/*.node.json'):
    try:
        d = json.loads(strip_comments(io.open(f, encoding='utf-8-sig').read()))
        nid = d.get('node', {}).get('id')
        asm = d.get('assembly')
        method = d.get('method')
        if nid and nid not in ('alg.point3d.voxel_downsample', 'alg.point3d.knn_search', 'alg.point3d.filter_cloud'):
            # 只审计 11 个新算子（排除已在部署清单里的）
            if not os.path.exists(os.path.join('comdll/algo/alg/output', os.path.basename(f))):
                new_ops.setdefault(asm, []).append((nid, method, os.path.basename(f)))
    except Exception as ex:
        print('PARSE-FAIL', f, ex)

print('\n=== 11 个新算子的导出探测 ===')
for asm, ops in sorted(new_ops.items()):
    methods = [m for _, m, _ in ops]
    st, info = exports_ok(os.path.join(ALG, asm), methods)
    print(f'\n{asm}: {st}')
    if st == 'OK':
        for nid, method, f in ops:
            flag = '✓存在' if method in info['found'] else '✗缺失'
            print(f'  {flag} {nid} → {method}')
        print(f'  小计: 存在 {len(info["found"])}/{len(methods)}')
    else:
        print('  加载失败详情:', info)
