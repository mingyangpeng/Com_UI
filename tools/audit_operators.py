# -*- coding: utf-8 -*-
"""alg 算子四层对账：源声明 ↔ 部署声明 ↔ 原生 DLL ↔（注册实态由宿主日志验证）。"""
import io, json, os, glob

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

def load_ids(folder):
    ids = {}
    for f in glob.glob(os.path.join(folder, '**', '*.node.json'), recursive=True):
        try:
            d = json.loads(strip_comments(io.open(f, encoding='utf-8-sig').read()))
            node = d.get('node', d)
            nid = node.get('id')
            if nid:
                # assembly/method 在 node.json 顶层（不在 node 子对象里）
                ids[nid] = (os.path.relpath(f, folder), d.get('assembly'), d.get('method'))
        except Exception as ex:
            print('PARSE-FAIL', f, ex)
    return ids

# 源声明 = alg 真实 cpp 代码里的 @comui-node 标注（唯一权威，绝不读子仓库自带 json）
import sys
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from gen_node_json import load_all_annotations, assembly_of
_annos, _ = load_all_annotations()
src = {}
for _key, _anno in _annos.items():
    _method = _anno.get('method', _key)   # 新版头文件标注显式声明 method（同入口可对应多节点）
    _nid = (_anno['meta'].get('node') or {}).get('id', '')
    if _nid:
        src[_nid] = (_anno['cpp'], assembly_of(_anno['cpp']), _method)
dep = load_ids('comdll/algo/alg/output')

print(f'源声明（alg cpp 真实标注）: {len(src)}')
print(f'部署声明（alg/output）: {len(dep)}')

missing = sorted(set(src) - set(dep))
extra = sorted(set(dep) - set(src))
print(f'\n=== 源有部署缺（{len(missing)}）===')
for m in missing:
    print(' ', m, '←', src[m][0], '| assembly:', src[m][1])
print(f'\n=== 部署有源无（{len(extra)}）===')
for e in extra:
    print(' ', e, '←', dep[e][0])

print('\n=== 部署侧 DLL 缺失检查 ===')
nodll = 0
for nid, (rel, asm, method) in sorted(dep.items()):
    if asm and not os.path.exists(os.path.join('comdll/algo/alg/output', asm)):
        print('  DLL-MISSING:', nid, '需要', asm); nodll += 1
print(f'  缺 DLL 的算子数: {nodll}' if nodll else '  全部在位')

print('\n=== 双方 id 同名但声明不一致 ===')
diff = 0
for nid in sorted(set(src) & set(dep)):
    if src[nid][1] != dep[nid][1] or src[nid][2] != dep[nid][2]:
        print(' ', nid, 'src:', src[nid][1:], 'dep:', dep[nid][1:]); diff += 1
print(f'  不一致数: {diff}' if diff else '  全部一致')

# ===== 第五层：DLL 导出表验证（json 声明的 method 必须真在 DLL 导出表里）=====
# 用 LoadLibraryEx(DONT_RESOLVE_DLL_REFERENCES) + GetProcAddress——与运行时 NativeAlgo 同款解析 API，
# 免依赖映射（不需要 PCL/opencv 可加载）。缓存句柄避免逐算子重复加载。
import ctypes
from ctypes import wintypes as wt

kernel32 = ctypes.WinDLL('kernel32')
_LoadLib = kernel32.LoadLibraryExW
_LoadLib.argtypes = [wt.LPCWSTR, wt.HANDLE, wt.DWORD]
_LoadLib.restype = wt.HMODULE
_GetProc = kernel32.GetProcAddress
_GetProc.argtypes = [ctypes.c_void_p, wt.LPCSTR]
_GetProc.restype = ctypes.c_void_p
_FreeLib = kernel32.FreeLibrary
_FreeLib.argtypes = [wt.HMODULE]
_DONT_RESOLVE = 0x00000001

print('\n=== 第五层：DLL 导出表验证（method ∈ 导出表）===')
_handles = {}
def _get_handle(asm):
    if asm not in _handles:
        p = os.path.abspath(os.path.join('comdll/algo/alg/output', asm))
        h = _LoadLib(p, None, _DONT_RESOLVE)
        _handles[asm] = h
    return _handles[asm]

export_miss = 0
load_fail = 0
for nid, (rel, asm, method) in sorted(dep.items()):
    if not asm or not method:
        continue
    h = _get_handle(asm)
    if not h:
        print(f'  LOAD-FAIL {nid} → {asm}'); load_fail += 1; continue
    if not _GetProc(h, method.encode('ascii')):
        print(f'  EXPORT-MISSING {nid} → {asm}!{method}（DLL 旧于 json 声明，需重建原生 DLL）')
        export_miss += 1
for asm, h in _handles.items():
    if h:
        _FreeLib(h)
if export_miss == 0 and load_fail == 0:
    print('  全部 method 在导出表中 ✓')
print(f'  入口缺失: {export_miss} | 加载失败: {load_fail}')

# ===== 第六层：算子级反向核对（DLL 的 Comui 系导出 ⊆ json 声明）=====
# 无主 Comui 导出 = C++ 有算子但缺 json（部署侧 json 漏生成的最后一种形态）。
# 非 Comui 导出（核心层 C API / C++ 修饰名 / algo_free）非算子入口，豁免。
print('=== 第六层：算子级反向核对（Comui 系导出 → json）===')
rev_miss = 0
for asm, h in sorted(_handles.items()):
    if not h:
        continue
    sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__))))
    from pe_exports import read_exports
    try:
        exps = set(read_exports(os.path.join('comdll/algo/alg/output', asm)))
    except Exception as ex:
        print(f'  [解析失败] {asm}: {str(ex)[:60]}')
        continue
    declared = {m for (r, a, m) in dep.values() if a == asm}
    comui = sorted(e for e in exps if 'Comui' in e and e != 'algo_free')
    extra = sorted(e for e in set(comui) - declared)
    rev_miss += len(extra)
    print(f'  {asm}: Comui 导出 {len(comui)} | json 已声明 {len(declared & set(comui))} | 无 json {len(extra)}')
    for e in extra:
        print(f'    ✗ {e}（C++ 有算子但缺 json——需补声明）')
print(f'  合计无 json 的算子入口: {rev_miss}' if rev_miss else '  全部算子入口都有 json ✓')

