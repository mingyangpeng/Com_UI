#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
smoke_ops.py —— alg 算子库全量冒烟测试（按 node.json 声明逐个真实调用 DLL）。

用法：
  python tools/smoke_ops.py                 # 全量：105 个算子逐个独立子进程调用，输出报告
  python tools/smoke_ops.py --filter 2d     # 只跑 id 含 2d 的算子
  python tools/smoke_ops.py --single <json> # 内部用：单算子调用，stdout 输出一行 JSON
  python tools/smoke_ops.py --verbose       # 显示每项的 error 消息

设计：
  - 严格复刻 C# NativeAlgoInvoker 的 C ABI（AlgoCParam/Image/Cloud/Input/Output）。
  - 每个算子在独立子进程执行（--single），彻底隔离崩溃/堆损坏；主进程汇总。
  - 输入按 node.json 的 inputs 端口类型构造合成图像（带纹理/边缘/圆）与点云（平面+圆+噪声）；
    参数按声明顺序 + default 构造（kind 按 type 映射）；text/path 特殊算子有 fixture 表。
  - 状态分类：
      PASS     rc=0 且输出符合 node.json 声明
      NO-IN    rc=1（输入缺失/路径未设置——需真实数据，非 bug）
      FAIL     rc=2/3/4 或输出数量不符（需调查）
      CRASH    子进程异常退出/超时/加载失败（需调查）
"""
import argparse
import ctypes
import glob
import json
import math
import os
import random
import subprocess
import sys
import tempfile
import time

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
OUT_DIR = os.path.join(ROOT, "comdll", "algo", "alg", "output")
THRID = os.path.join(ROOT, "comdll", "algo", "alg", "thrid")

# ----------------------------- C ABI 结构（与 NativeAlgo.cs 逐字段对齐） -----------------------------
class AlgoParam(ctypes.Structure):
    _fields_ = [("kind", ctypes.c_int32), ("d", ctypes.c_double),
                ("i", ctypes.c_int32), ("s", ctypes.c_char_p)]

class AlgoImage(ctypes.Structure):
    _fields_ = [("width", ctypes.c_int32), ("height", ctypes.c_int32),
                ("bgra", ctypes.POINTER(ctypes.c_uint8))]

class AlgoCloud(ctypes.Structure):
    _fields_ = [("count", ctypes.c_int32), ("xyz", ctypes.POINTER(ctypes.c_float)),
                ("rgb", ctypes.POINTER(ctypes.c_uint8))]

class AlgoInput(ctypes.Structure):
    _fields_ = [("paramCount", ctypes.c_int32), ("params", ctypes.POINTER(AlgoParam)),
                ("imageCount", ctypes.c_int32), ("images", ctypes.POINTER(AlgoImage)),
                ("cloudCount", ctypes.c_int32), ("clouds", ctypes.POINTER(AlgoCloud))]

class AlgoImageOut(ctypes.Structure):
    _fields_ = [("width", ctypes.c_int32), ("height", ctypes.c_int32),
                ("bgra", ctypes.POINTER(ctypes.c_uint8))]

class AlgoCloudOut(ctypes.Structure):
    _fields_ = [("count", ctypes.c_int32), ("xyz", ctypes.POINTER(ctypes.c_float)),
                ("rgb", ctypes.POINTER(ctypes.c_uint8))]

class AlgoOutput(ctypes.Structure):
    _fields_ = [("imageCount", ctypes.c_int32), ("images", ctypes.POINTER(AlgoImageOut)),
                ("cloudCount", ctypes.c_int32), ("clouds", ctypes.POINTER(AlgoCloudOut)),
                ("error", ctypes.c_char_p)]


# ----------------------------- 输入 fixture -----------------------------
def make_image(w=96, h=96, rich=False, shift=0):
    """带棋盘格/圆/渐变的 BGRA 图——让边缘/角点/轮廓/霍夫/模板类算子有可检测结构。
    rich=True 时叠加随机纹理（为特征描述子匹配类算子提供足够 FAST 角点）；
    shift>0 时第二幅图做平移，模拟真实对位场景（两幅完全相同的图会让单应估计退化）。"""
    buf = (ctypes.c_uint8 * (w * h * 4))()
    rng = random.Random(12345 + shift)
    for y in range(h):
        for x in range(w):
            i = (y * w + x) * 4
            checker = 180 if (((x + shift) // 8 + y // 8) % 2 == 0) else 60
            if ((x + shift - w / 2) ** 2 + (y - h / 2) ** 2) < (w * 0.3) ** 2:
                checker = 235
            grd = int(x / w * 40)
            if rich:
                checker = max(0, min(255, checker + rng.randint(-70, 70)))
            buf[i] = min(255, checker + grd)      # B
            buf[i + 1] = min(255, checker // 2)   # G
            buf[i + 2] = 255 - checker // 3       # R
            buf[i + 3] = 255                      # A
    img = AlgoImage(w, h, ctypes.cast(buf, ctypes.POINTER(ctypes.c_uint8)))
    return img, buf


def make_cloud(points):
    """把 Python 点列表 [(x,y,z),...] 包成 AlgoCloud（调用方持有 buffers）。"""
    xyz = (ctypes.c_float * (len(points) * 3))()
    rgb = (ctypes.c_uint8 * (len(points) * 3))()
    for i, (x, y, z) in enumerate(points):
        xyz[i * 3], xyz[i * 3 + 1], xyz[i * 3 + 2] = x, y, z
        rgb[i * 3], rgb[i * 3 + 1], rgb[i * 3 + 2] = 200, 120, 60
    c = AlgoCloud(len(points), ctypes.cast(xyz, ctypes.POINTER(ctypes.c_float)),
                  ctypes.cast(rgb, ctypes.POINTER(ctypes.c_uint8)))
    return c, xyz, rgb


# 几何专用算子的输入形状（id 子串 → 点生成器）
CLOUD_SHAPES = {
    "bump": lambda: ([(random.uniform(-1, 1), random.uniform(-1, 1), random.gauss(0, 0.001)) for _ in range(800)] +
                     [(0.1 * math.cos(a), 0.1 * math.sin(a), 0.03 + random.gauss(0, 0.001)) for a in
                      (2 * math.pi * k / 200 for k in range(200))]),       # 基面 + 凸台
    "circle": lambda: [(0.3 * math.cos(2 * math.pi * k / 300),
                        0.3 * math.sin(2 * math.pi * k / 300), 0.05) for k in range(300)],  # XY 平面圆（z∈[0,0.1]）
    # 2D 轮廓（像素尺度：epsilon=3 默认容差需轮廓坐标在数十像素量级，否则退化 <3 顶点）
    "poly": lambda: [(x * 60, y * 60, 0.05) for x, y in
                     [(0, 0), (1, 0), (1, 1), (0, 1), (0, 0), (0.5, 0.5), (1, 0.2), (0.2, 0.8)]],
}

def cloud_shape_for(op_id, index):
    """按算子 id 选择点云形状；未命中 = 默认 平面+立体圆。"""
    random.seed(42 + index)
    if "bump" in op_id or "dome" in op_id:
        pts = CLOUD_SHAPES["bump"]()
    elif "circle" in op_id:
        pts = CLOUD_SHAPES["circle"]()
    elif "poly" in op_id or "convexity" in op_id:
        pts = CLOUD_SHAPES["poly"]()
    else:
        pts = []
        for _ in range(600):
            x, y = random.uniform(-1, 1), random.uniform(-1, 1)
            pts.append((x, y, random.gauss(0, 0.002)))
        for k in range(600):
            a = 2 * math.pi * k / 600
            pts.append((0.4 * math.cos(a), 0.4 * math.sin(a), 0.5))
    return make_cloud(pts)


def make_fixture_files(tmpdir):
    """生成 text/path 参数用的真实文件（测试图 + PCD/PLY/TXT 点云）。"""
    img_path = os.path.join(tmpdir, "fixture.png")
    pcd_path = os.path.join(tmpdir, "fixture.pcd")
    ply_path = os.path.join(tmpdir, "fixture.ply")
    txt_path = os.path.join(tmpdir, "fixture.xyz")
    # 用 OpenCV 生成测试图（Python 侧仅用于造 fixture，非算子依赖）
    try:
        import cv2
        import numpy as np
        a = np.zeros((96, 96, 4), dtype=np.uint8)
        for y in range(96):
            for x in range(96):
                v = 180 if ((x // 8 + y // 8) % 2 == 0) else 60
                if (x - 48) ** 2 + (y - 48) ** 2 < 28 ** 2:
                    v = 235
                a[y, x] = [v, v // 2, 255 - v // 3, 255]
        cv2.imwrite(img_path, a)
    except Exception:
        img_path = ""
    # 点云样本（平面 + 圆）
    random.seed(7)
    pts = []
    for _ in range(500):
        x, y = random.uniform(-1, 1), random.uniform(-1, 1)
        pts.append((x, y, random.gauss(0, 0.002)))
    for k in range(300):
        a2 = 2 * math.pi * k / 300
        pts.append((0.4 * math.cos(a2), 0.4 * math.sin(a2), 0.5))
    # PCD（PCL 的默认 type=0 格式）
    with open(pcd_path, "w", encoding="ascii") as f:
        f.write("# .PCD v0.7 - Point Cloud Data file format\nVERSION 0.7\nFIELDS x y z\n"
                f"SIZE 4 4 4\nTYPE F F F\nCOUNT 1 1 1\nWIDTH {len(pts)}\nHEIGHT 1\n"
                "VIEWPOINT 0 0 0 1 0 0 0\nPOINTS " + str(len(pts)) + "\nDATA ascii\n")
        for x, y, z in pts:
            f.write(f"{x:.4f} {y:.4f} {z:.4f}\n")
    # PLY（type=1）
    with open(ply_path, "w", encoding="ascii") as f:
        f.write(f"ply\nformat ascii 1.0\nelement vertex {len(pts)}\n"
                "property float x\nproperty float y\nproperty float z\nend_header\n")
        for x, y, z in pts:
            f.write(f"{x:.4f} {y:.4f} {z:.4f}\n")
    # TXT（type=2）
    with open(txt_path, "w", encoding="ascii") as f:
        for x, y, z in pts:
            f.write(f"{x:.4f} {y:.4f} {z:.4f}\n")
    return img_path, pcd_path, ply_path, txt_path


# type → ABI kind
TYPE_KIND = {"number": 0, "int": 1, "text": 2, "path": 2, "bool": 3, "boolean": 3}

def default_of(p):
    d = p.get("default", None)
    t = p["type"].strip().lower()
    if t in ("number", "double", "float"):
        try: return float(d)
        except (TypeError, ValueError): return 0.0
    if t in ("int", "int32"):
        try: return int(d)
        except (TypeError, ValueError): return 0
    if t in ("bool", "boolean"):
        return 1 if str(d).lower() in ("true", "1") else 0
    return d if isinstance(d, str) else ""


def param_value(p, fixture):
    """返回 (kind, value)。对默认空的 text/path 参数给合理 fixture。"""
    t = p["type"].strip().lower()
    name = p["name"]
    val = default_of(p)
    img_path, pcd_path, ply_path, txt_path = fixture
    if t not in ("text", "path"):
        return TYPE_KIND.get(t, 2), val
    if t in ("text", "path"):
        v = str(val or "")
        if not v.strip():
            lname = name.lower()
            if lname in ("img_path", "image_path", "path") and "transform" not in lname:
                # path 名歧义：load_cloud/save_cloud_ex 用 pcd，image2d.read 用 img
                pass
            if "camera_matrix" in lname:
                v = "800,0,320,0,800,240,0,0,1"
            elif "dist_coeffs" in lname:
                v = "0,0,0,0,0"
            elif "notch_points" in lname:
                v = "12,12"
            elif "m" == lname:
                v = str(p.get("default", "") or "1,0,0,0,1,0")
            elif "polygon_xy" in lname:
                v = "0,0,1,0,1,1,0,1"
            elif "theoretical" in lname or "plane_params" in lname:
                v = "0,0,1,0"
            elif "obb_params" in lname:
                v = str(p.get("default", "") or "0,0,0,1,1,1,1,0,0,0,1,0")
            elif "transform_matrix" in lname or "init_transform" in lname:
                v = "1,0,0,0,0,1,0,0,0,0,1,0,0,0,0,1"
            elif "folder" in lname or "recipe_path" in lname or "common_path" in lname:
                v = ""      # SICK 真实数据不可造 → 保持空（预期 rc=1）
            elif "transform_file" in lname:
                v = ""      # 可选文件 → 空
            elif lname == "path":
                v = pcd_path  # 点云文件（PCD，type=0 默认格式）
            elif lname in ("img_path", "image_path"):
                v = img_path
            elif "path" in lname:
                v = pcd_path
        if v and not os.path.isabs(v) and ("\\" in v or "/" in v) and "0" not in v[:3]:
            # 相对路径 fixture 保持原样（工作目录 = output）
            pass
    return TYPE_KIND.get(t, 2), v


def run_single(json_path):
    """子进程内执行单算子，stdout 输出一行 JSON。"""
    result = {"id": "", "file": os.path.basename(json_path), "status": "CRASH",
              "rc": None, "err": "", "out_images": None, "out_clouds": None,
              "exp_images": 0, "exp_clouds": 0, "msg": ""}
    try:
        d = json.load(open(json_path, encoding="utf-8-sig"))
        node = d.get("node", {})
        result["id"] = node.get("id", "")
        if d.get("runtime", "native").lower() != "native":
            result["status"] = "SKIP"; result["msg"] = "non-native"; return result
        asm, method = d.get("assembly", ""), d.get("method", "")
        dll = os.path.join(OUT_DIR, asm)
        if not os.path.isfile(dll):
            result["status"] = "CRASH"; result["msg"] = f"DLL 缺失 {asm}"; return result

        # 依赖目录：output + thrid 各 bin
        dll_dirs = [OUT_DIR,
                    os.path.join(THRID, "opencv-4.4.0", "bin"),
                    os.path.join(THRID, "PCL-1.9.1", "bin"),
                    os.path.join(THRID, "geos-3.15.0", "bin")]
        add = getattr(ctypes, "AddDllDirectory", None)
        cookies = []
        if add:
            for p in dll_dirs:
                if os.path.isdir(p):
                    cookies.append(add(p))
        lib = ctypes.WinDLL(dll)
        try:
            fn = getattr(lib, method)
        except AttributeError:
            result["status"] = "CRASH"; result["msg"] = f"导出缺失 {method}"; return result
        fn.argtypes = [ctypes.POINTER(AlgoInput), ctypes.POINTER(AlgoOutput)]
        fn.restype = ctypes.c_int32
        free_fn = None
        try:
            free_fn = lib.algo_free
            free_fn.argtypes = [ctypes.c_void_p]
            free_fn.restype = None
        except AttributeError:
            pass

        with tempfile.TemporaryDirectory(prefix="smoke_") as tmp:
            fixture = make_fixture_files(tmp)
            # 参数
            params = (AlgoParam * max(1, len(d.get("params", []))))()
            utf8 = []
            for i, p in enumerate(d.get("params", [])):
                kind, v = param_value(p, fixture)
                if kind == 0:
                    params[i] = AlgoParam(0, float(v), 0, None)
                elif kind == 1:
                    params[i] = AlgoParam(1, 0.0, int(v), None)
                elif kind == 3:
                    params[i] = AlgoParam(3, 0.0, int(bool(v)), None)
                else:
                    b = str(v or "").encode("utf-8")
                    utf8.append(b)
                    params[i] = AlgoParam(2, 0.0, 0, b)
            # 输入端口（按声明顺序）——几何算子用专用形状 fixture
            imgs, clouds = [], []
            img_bufs, cloud_bufs = [], []
            op_id = result["id"]
            for idx, port in enumerate(d.get("inputs", [])):
                if port.get("type", "image") == "cloud":
                    c, xyz, rgb = cloud_shape_for(op_id, idx)
                    clouds.append(c); cloud_bufs += [xyz, rgb]
                else:
                    # feature_align：丰富纹理 + 第二幅平移 3px（避免相同图导致单应退化）
                    rich = "feature_align" in op_id
                    im, buf = make_image(rich=rich, shift=3 * idx if rich else 0)
                    imgs.append(im); img_bufs.append(buf)
            img_arr = (AlgoImage * max(1, len(imgs)))(*imgs) if imgs else None
            cloud_arr = (AlgoCloud * max(1, len(clouds)))(*clouds) if clouds else None
            inp = AlgoInput(len(d.get("params", [])),
                            ctypes.cast(params, ctypes.POINTER(AlgoParam)) if params else None,
                            len(imgs), ctypes.cast(img_arr, ctypes.POINTER(AlgoImage)) if img_arr else None,
                            len(clouds), ctypes.cast(cloud_arr, ctypes.POINTER(AlgoCloud)) if cloud_arr else None)
            out = AlgoOutput()
            rc = fn(ctypes.byref(inp), ctypes.byref(out))
            result["rc"] = rc
            err = out.error.decode("utf-8", "replace") if out.error else ""
            result["err"] = err[:300]
            result["out_images"] = out.imageCount
            result["out_clouds"] = out.cloudCount
            result["exp_images"] = sum(1 for p in d.get("outputs", []) if p.get("type") != "cloud")
            result["exp_clouds"] = sum(1 for p in d.get("outputs", []) if p.get("type") == "cloud")
            # 释放 DLL 输出
            if free_fn:
                for i in range(max(0, out.imageCount)):
                    try:
                        o = out.images[i]
                        if o.bgra: free_fn(ctypes.cast(o.bgra, ctypes.c_void_p))
                    except Exception: pass
                for i in range(max(0, out.cloudCount)):
                    try:
                        o = out.clouds[i]
                        if o.xyz: free_fn(ctypes.cast(o.xyz, ctypes.c_void_p))
                        if o.rgb: free_fn(ctypes.cast(o.rgb, ctypes.c_void_p))
                    except Exception: pass
                for ptr in (out.images, out.clouds):
                    if ptr:
                        try: free_fn(ctypes.cast(ptr, ctypes.c_void_p))
                        except Exception: pass
            # 分类
            if rc == 0:
                if out.imageCount >= result["exp_images"] and out.cloudCount >= result["exp_clouds"]:
                    result["status"] = "PASS"
                    if err: result["msg"] = "msg:" + err[:80]
                else:
                    result["status"] = "FAIL"
                    result["msg"] = f"输出不符：期望 img{result['exp_images']}/cloud{result['exp_clouds']}，实际 img{out.imageCount}/cloud{out.cloudCount}"
            elif rc == 1:
                result["status"] = "NO-IN"
                result["msg"] = err[:120] or "输入缺失"
            else:
                result["status"] = "FAIL"
                result["msg"] = err[:160] or f"rc={rc}"
        for c in cookies:
            try: ctypes.RemoveDllDirectory(c)
            except Exception: pass
    except Exception as ex:
        result["status"] = "CRASH"
        result["msg"] = f"{type(ex).__name__}: {str(ex)[:180]}"
    print("SMOKE_RESULT=" + json.dumps(result, ensure_ascii=False))


def main():
    ap = argparse.ArgumentParser(description=__doc__,
                                 formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--single", help="内部用：单算子 json 路径")
    ap.add_argument("--filter", default="", help="只跑 id 含该串的算子")
    ap.add_argument("--verbose", action="store_true", help="显示每项 err/msg")
    args = ap.parse_args()

    if args.single:
        run_single(args.single)
        return 0

    files = sorted(glob.glob(os.path.join(OUT_DIR, "*.node.json")))
    if args.filter:
        keep = []
        for f in files:
            try:
                d = json.load(open(f, encoding="utf-8-sig"))
                if args.filter.lower() in d.get("node", {}).get("id", "").lower():
                    keep.append(f)
            except Exception: pass
        files = keep
    print(f"=== 冒烟测试 {len(files)} 个算子（独立子进程）===\n")
    results = []
    t0 = time.time()
    for idx, f in enumerate(files, 1):
        try:
            r = subprocess.run([sys.executable, __file__, "--single", f],
                               capture_output=True, text=True, encoding="utf-8",
                               errors="replace", timeout=60, cwd=ROOT)
            line = next((ln for ln in (r.stdout or "").splitlines()
                         if ln.startswith("SMOKE_RESULT=")), None)
            if line:
                item = json.loads(line[len("SMOKE_RESULT="):])
            else:
                item = {"id": os.path.basename(f), "file": os.path.basename(f),
                        "status": "CRASH", "rc": r.returncode,
                        "err": (r.stderr or "")[:200], "msg": "无结果行",
                        "out_images": None, "out_clouds": None, "exp_images": 0, "exp_clouds": 0}
        except subprocess.TimeoutExpired:
            item = {"id": os.path.basename(f), "file": os.path.basename(f),
                    "status": "CRASH", "rc": None, "err": "", "msg": "超时 60s",
                    "out_images": None, "out_clouds": None, "exp_images": 0, "exp_clouds": 0}
        results.append(item)
        mark = {"PASS": "✓", "NO-IN": "-", "FAIL": "✗", "CRASH": "!", "SKIP": " "}.get(item["status"], "?")
        print(f"[{idx:3d}/{len(files)}] {mark} {item['id']:<46s} rc={str(item.get('rc')):<4s} "
              f"img={item.get('out_images')}/{item.get('exp_images')} cloud={item.get('out_clouds')}/{item.get('exp_clouds')}"
              + (f"  {item.get('msg','')[:60]}" if args.verbose and item.get("msg") else ""), flush=True)

    # 汇总
    from collections import Counter
    cnt = Counter(r["status"] for r in results)
    print(f"\n=== 汇总（耗时 {time.time()-t0:.0f}s）===")
    for k in ("PASS", "NO-IN", "FAIL", "CRASH", "SKIP"):
        print(f"  {k:<6s} {cnt.get(k,0):3d}")
    report = os.path.join(ROOT, "smoke_report.json")
    with open(report, "w", encoding="utf-8") as fp:
        json.dump(results, fp, ensure_ascii=False, indent=2)
    print(f"\n报告：{report}")
    fails = [r for r in results if r["status"] in ("FAIL", "CRASH")]
    if fails:
        print(f"\n=== 需调查 {len(fails)} 项 ===")
        for r in fails:
            print(f"  {r['id']:<46s} {r['status']:<5s} rc={r.get('rc')} {r.get('err','')[:120]} {r.get('msg','')[:80]}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
