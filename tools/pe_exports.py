# -*- coding: utf-8 -*-
"""纯 Python PE 导出表解析（零依赖、零加载——不需要 DLL 可运行）。
用法：python tools/pe_exports.py <dll路径>  → 打印全部导出名；
     python tools/pe_exports.py <dll路径> 方法1 方法2 ... → 逐方法报存在性。"""
import struct
import sys


def read_exports(path):
    data = open(path, 'rb').read()
    if data[:2] != b'MZ':
        raise ValueError('not MZ')
    e_lfanew = struct.unpack_from('<I', data, 0x3C)[0]
    if data[e_lfanew:e_lfanew + 4] != b'PE\x00\x00':
        raise ValueError('not PE')
    coff = e_lfanew + 4
    num_sections, opt_size = struct.unpack_from('<H', data, coff + 2)[0], struct.unpack_from('<H', data, coff + 16)[0]
    opt = coff + 20
    magic = struct.unpack_from('<H', data, opt)[0]
    pe32plus = magic == 0x20B
    # DataDirectory 起始：PE32+ 在 opt+112，PE32 在 opt+100；导出表=第 0 项
    dd_off = opt + (112 if pe32plus else 100)
    exp_rva, exp_size = struct.unpack_from('<II', data, dd_off)
    if exp_rva == 0:
        return []
    # 节表：把 RVA 转文件偏移
    sec = opt + opt_size
    sections = []
    for i in range(num_sections):
        s = sec + i * 40
        vsize, vaddr, rsize, roff = struct.unpack_from('<IIII', data, s + 8)
        sections.append((vaddr, vsize, roff, rsize))

    def rva2off(rva):
        for vaddr, vsize, roff, rsize in sections:
            if vaddr <= rva < vaddr + max(vsize, rsize):
                return roff + (rva - vaddr)
        raise ValueError(f'rva {rva:#x} 不在任何节内')

    eo = rva2off(exp_rva)
    # IMAGE_EXPORT_DIRECTORY：Base@+16 / NumberOfFunctions@+20 / NumberOfNames@+24 /
    # AddressOfFunctions@+28 / AddressOfNames@+32 / AddressOfNameOrdinals@+36
    nfuncs = struct.unpack_from('<I', data, eo + 20)[0]
    nnames = struct.unpack_from('<I', data, eo + 24)[0]
    names_rva = struct.unpack_from('<I', data, eo + 32)[0]
    names_off = rva2off(names_rva)
    out = []
    for i in range(nnames):
        nrva = struct.unpack_from('<I', data, names_off + i * 4)[0]
        no = rva2off(nrva)
        end = data.index(b'\x00', no)
        out.append(data[no:end].decode('ascii', errors='replace'))
    return out


if __name__ == '__main__':
    path = sys.argv[1]
    names = read_exports(path)
    print(f'{path}: 导出总数 {len(names)}')
    if len(sys.argv) > 2:
        for m in sys.argv[2:]:
            print(('  ✓ ' if m in names else '  ✗ ') + m)
    else:
        for n in names:
            print(' ', n)
