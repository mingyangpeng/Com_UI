#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
build_alg.py —— alg 算子库一键构建流水线（源码 → DLL → node.json → 校验 → 部署）。

背景（重要）：
  submodule `comdll/algo/alg` 已自包含：源码（src/ + integration/comui 带标注）+ thrid/ 头文件
  + 预编译 lib/DLL（476 个二进制经 Git LFS 提交，commit da35a86+）。构建不再依赖外部 SDK/junction。

目录契约（C# + alg，无 AlgProject 中间层）：
  comdll/algo/alg/output     = 部署目录（与顶层 CMakeLists.txt 同级，alg/.gitignore 已忽略）：
                               编译出的 6 个算法 DLL + libomp + 第三方运行时 DLL + 脚本生成的 node.json。
                               C# 宿主从这里同时读 node.json 与 DLL。
  node.json 权威源 = integration/comui/*_comui.cpp 的 @comui-node 标注（子仓库自带 105 个 node.json
                     仅作参考，不直接使用）。

流程（build 子命令）：
  0) 环境体检：git / CMake / VS2022 C++ 工具链 / thrid（子仓库自带）/ 稀疏检出
  1) 更新 submodule（可选 --no-pull）：fetch + ff-only，并更新父仓库索引指针
  2) 确保 submodules 的 thrid/tests 已稀疏检出，LFS 指针已下载为真实文件
  3) 源码同步：调 sync_alg.py sync --write（从 cpp 标注重建 node.json 到 output）
  4) 编译：DevShell + cmake 配置 + cmake --build Release——产物由 CMake 直接输出到 alg/output
  5) 部署：libomp140（System32）+ 第三方运行时 DLL（thrid 各 bin）兜底到 alg/output
     （6 个算法 DLL 已由 CMake 直接输出到 output/，此处仅校验在位）
  6) 校验：gen check + audit_operators 六层对账 + 真实 LoadLibrary（解析依赖）
  7) 测试（可选 --no-test）：ctest，自动把子仓库 thrid 各 bin 加进 PATH
  8) 清理（可选 --no-clean）：删 build 目录

用法：
  python tools/build_alg.py env                       # 只体检环境（不落盘）
  python tools/build_alg.py build                     # 全流程
  python tools/build_alg.py build --no-pull           # 不拉代码，用当前源码编译
  python tools/build_alg.py build --no-test           # 跳过 ctest
  python tools/build_alg.py build --no-clean          # 保留 build 便于调试
  python tools/build_alg.py deploy                    # 只部署已有产物（不编译）
  python tools/build_alg.py verify                    # 只跑校验（gen/audit/load）
  python tools/build_alg.py test                      # 只跑 ctest（需 build 还在）
  python tools/build_alg.py clean                     # 清理 build 目录

注意：
  - Windows + PowerShell 环境；VS 需 C++ 工作负载。脚本通过 DevShell 初始化 cl.exe，
    会自动清除 HTTPS_PROXY 等大小写重复变量（否则 Enter-VsDevShell 报"已添加项"）。
  - 首次在稀疏检出环境补 thrid 时可能触发 LFS/blob 按需下载（2 万文件），
    脚本会检测并提示（需 git lfs + 代理）；已检出的仓库秒级完成。
  - 构建失败时用 --no-clean 保留现场，日志在 <submodule>/build/build_release.log。
"""
import argparse
import ctypes
import glob
import os
import re
import shutil
import subprocess
import sys

PROJECT_ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
ALG_ROOT = os.path.join(PROJECT_ROOT, "comdll", "algo", "alg")
# 部署目录：与顶层 CMakeLists.txt 同级的 output/（node.json + 全部运行时 DLL）。
# CMake 已配置 Release 产物直接输出到此目录（顶层 CMakeLists.txt 的 ALG_OUTPUT_DIR），
# 故 OUT_DIR == OUTPUT_DIR：编译即部署，deploy 只补 libomp 与第三方 DLL 兜底。
OUTPUT_DIR = os.path.join(ALG_ROOT, "output")
BUILD_DIR = os.path.join(ALG_ROOT, "build")
OUT_DIR = OUTPUT_DIR
TOOLS = os.path.join(PROJECT_ROOT, "tools")
DLLS = ["CommonAlg.dll", "Shapely2DCore.dll", "Shapely3DCore.dll",
        "Image2DAlg.dll", "Point3DAlg.dll", "BusinessAlg.dll"]
OMP_DLL = "libomp140.x86_64.dll"
# thrid 现在随 submodule 自带（LFS），默认直接用子仓库路径
DEFAULT_THRID = os.path.join(ALG_ROOT, "thrid")
THRID_BINS = [r"opencv-4.4.0\bin", r"PCL-1.9.1\bin", r"geos-3.15.0\bin"]
# 第三方运行时 DLL 的来源目录（部署时拷 *.dll，跳过 *debug*）
THRID_DLL_DIRS = [
    os.path.join(DEFAULT_THRID, "opencv-4.4.0", "bin"),
    os.path.join(DEFAULT_THRID, "PCL-1.9.1", "bin"),
    os.path.join(DEFAULT_THRID, "geos-3.15.0", "bin"),
    os.path.join(DEFAULT_THRID, "PCL-1.9.1", "3rdParty", "OpenNI2", "Redist"),
]

# VS / CMake 常见安装位置（可用环境变量覆盖：ALG_CMAKE / ALG_VSDEVShell）
CMAKE_CANDIDATES = [r"D:\dev\CMake\bin\cmake.exe", r"C:\Program Files\CMake\bin\cmake.exe"]
VS_ROOT_CANDIDATES = [r"D:\dev\Microsoft Visual Studio\2022\Community",
                      r"C:\Program Files\Microsoft Visual Studio\2022\Community"]


def run(cmd, cwd=None, env=None, capture=False, check=False, quiet=False):
    if not quiet:
        print("  $", " ".join(str(c) for c in cmd), flush=True)
    r = subprocess.run([str(c) for c in cmd], cwd=cwd, env=env,
                       stdout=subprocess.PIPE if capture else None,
                       stderr=subprocess.STDOUT if capture else None,
                       text=True, encoding="utf-8", errors="replace")
    if check and r.returncode:
        raise RuntimeError(f"命令失败(exit={r.returncode}): {' '.join(str(c) for c in cmd)}")
    return r


def powershell(script, capture=False):
    """在独立 PowerShell 会话执行脚本片段。"""
    cmd = ["powershell.exe", "-NoProfile", "-NonInteractive",
           "-ExecutionPolicy", "Bypass", "-Command", script]
    return run(cmd, capture=capture)


def ps_quote(path):
    return "'" + str(path).replace("'", "''") + "'"


def find_cmake():
    env_cmake = os.environ.get("ALG_CMAKE")
    if env_cmake and os.path.isfile(env_cmake):
        return env_cmake
    for p in CMAKE_CANDIDATES:
        if os.path.isfile(p):
            return p
    return shutil.which("cmake")


def find_vs():
    """返回 (vs_root, devshell_dll, instance_id)；找不到返回 (None, None, None)。"""
    vswhere = os.path.join(os.environ.get("ProgramFiles(x86)", r"C:\Program Files (x86)"),
                           "Microsoft Visual Studio", "Installer", "vswhere.exe")
    if not os.path.isfile(vswhere):
        vswhere = r"C:\Program Files (x86)\Microsoft Visual Studio\Installer\vswhere.exe"
    if not os.path.isfile(vswhere):
        return None, None, None
    base = [vswhere, "-latest", "-products", "*",
            "-requires", "Microsoft.VisualStudio.Component.VC.Tools.x86.x64"]
    def query(prop):
        r = subprocess.run(base + ["-property", prop],
                           capture_output=True, text=True, errors="replace")
        for line in (r.stdout or "").splitlines():
            if line.strip():
                return line.strip()
        return None
    root, inst = query("installationPath"), query("instanceId")
    if not root or not inst:
        return None, None, None
    dll = os.path.join(root, "Common7", "Tools", "Microsoft.VisualStudio.DevShell.dll")
    return root, dll if os.path.isfile(dll) else None, inst


def vsdevshell_prefix():
    """PowerShell 初始化片段：DevShell + 清代理重复变量。"""
    _, dll, inst = find_vs()
    if not dll or not inst:
        raise RuntimeError("未找到 VS2022 C++ 工具链 / DevShell.dll")
    return (f"Import-Module {ps_quote(dll)}; "
            "Remove-Item Env:HTTPS_PROXY,Env:https_proxy,Env:HTTP_PROXY,Env:http_proxy -ErrorAction SilentlyContinue; "
            f"Enter-VsDevShell -VsInstanceId {ps_quote(inst)} -SkipAutomaticLocation "
            "-DevCmdArguments '-arch=x64 -host_arch=x64' | Out-Null; ")


def thrid_health(thrid):
    """检查 thrid 是否完整可用：目录 / bin / lib 数 / LFS 指针未下载。
    返回 (ok, 详情行列表)。"""
    lines = []
    ok = True
    if not os.path.isdir(thrid):
        return False, [f"✗ thrid 目录不存在：{thrid}"]
    for b in THRID_BINS:
        p = os.path.join(thrid, b)
        ok &= os.path.isdir(p)
        lines.append(f"{b}: {'OK' if os.path.isdir(p) else '✗ 缺失'}")
    libs = glob.glob(os.path.join(thrid, "*", "lib", "*.lib"))
    lines.append(f"预编译 lib: {len(libs)}+ 个")
    ok &= len(libs) > 0
    # 抽查几个关键 lib 是否仍是 LFS 指针（未 smudge）
    probes = [os.path.join(thrid, "geos-3.15.0", "lib", "geos_c.lib"),
              os.path.join(thrid, "PCL-1.9.1", "lib", "pcl_common_release.lib")]
    ptr = []
    for p in probes:
        if os.path.isfile(p):
            try:
                with open(p, "rb") as f:
                    if f.read(40).lstrip().startswith(b"version https://git-lfs"):
                        ptr.append(os.path.basename(p))
            except OSError:
                pass
    if ptr:
        lines.append(f"✗ LFS 指针未下载：{', '.join(ptr)}（先 git lfs pull）")
        ok = False
    return ok, lines


def check_env(thrid):
    ok = True
    print("=== 环境体检 ===")
    cmake = find_cmake()
    print(f"  CMake      : {cmake or '✗ 未找到'}")
    ok &= bool(cmake)
    if cmake:
        r = subprocess.run([cmake, "--version"], capture_output=True, text=True, errors="replace")
        print(f"               {(r.stdout or '').splitlines()[0] if r.stdout else '?'}")

    root, dll, inst = find_vs()
    print(f"  VS2022     : {root or '✗ 未找到'}  (instance={inst or '-'})")
    print(f"  DevShell   : {'OK' if dll else '✗ 未找到'}")
    ok &= bool(root and dll and inst)

    print(f"  submodule  : {ALG_ROOT}")
    ok &= os.path.isdir(os.path.join(ALG_ROOT, "src"))
    print(f"                src/: {'OK' if os.path.isdir(os.path.join(ALG_ROOT, 'src')) else '✗ 缺失（先 sync_alg.py init）'}")
    print(f"                tests/: {'OK' if os.path.isdir(os.path.join(ALG_ROOT, 'tests')) else '✗ 缺失（build 会自动补 sparse-checkout）'}")

    print(f"  thrid      : {thrid}")
    th_ok, th_lines = thrid_health(thrid)
    for ln in th_lines:
        print("                " + ln)
    ok &= th_ok
    print(f"  output 目录: {OUTPUT_DIR}  ({'OK' if os.path.isdir(OUTPUT_DIR) else '（首次构建/部署时自动创建）'})")
    print(f"\n{'✓ 环境就绪' if ok else '✗ 环境有缺项，请按上面提示处理'}")
    return 0 if ok else 2


def git_update():
    print("\n=== 1) 更新 submodule ===")
    r = run(["git", "-C", ALG_ROOT, "fetch", "origin", "main"], capture=True)
    if r.returncode:
        print("  fetch 失败，输出：\n", (r.stdout or "")[-1500:])
        return 1
    r = run(["git", "-C", ALG_ROOT, "rev-parse", "--short", "HEAD"], capture=True, check=True)
    old = r.stdout.strip()
    r2 = run(["git", "-C", ALG_ROOT, "rev-parse", "--short", "origin/main"], capture=True, check=True)
    new = r2.stdout.strip()
    print(f"  submodule HEAD: {old}  origin/main: {new}")
    if old != new:
        rc = run(["git", "-C", ALG_ROOT, "merge", "--ff-only", "origin/main"]).returncode
        if rc:
            print("  ✗ fast-forward 失败（有本地改动？）")
            return rc
        run(["git", "add", "comdll/algo/alg"], cwd=PROJECT_ROOT, check=True)
        print("  父仓库索引已更新 submodule 指针")
    else:
        print("  已是最新")
    return 0


def sync_source():
    print("\n=== 2) 同步源码 + 重建 node.json ===")
    return run([sys.executable, os.path.join(TOOLS, "sync_alg.py"), "sync", "--write"],
               cwd=PROJECT_ROOT).returncode


def prepare_build(thrid, cmake):
    print("\n=== 准备构建环境 ===")
    # 稀疏检出补 tests + thrid（cmake 顶层 add_subdirectory(tests)；thrid 提供 lib/DLL）
    r = run(["git", "-C", ALG_ROOT, "sparse-checkout", "list"], capture=True, quiet=True)
    current = (r.stdout or "").split()
    need = [p for p in ("tests", "thrid") if p not in current]
    if need:
        print(f"  稀疏检出补 {'/'.join(need)}（首次会按需下载 blob/LFS，可能较久）...")
        rc = run(["git", "-C", ALG_ROOT, "sparse-checkout", "add", *need],
                 cwd=PROJECT_ROOT).returncode
        if rc:
            print("  ✗ 稀疏检出失败（网络/LFS？配好代理与 git lfs 后重试）")
            return rc
    else:
        print("  稀疏检出已含 tests/ 与 thrid/")

    # thrid 完整性（LFS 指针是否已下载）
    th_ok, th_lines = thrid_health(thrid)
    for ln in th_lines:
        print("  " + ln)
    if not th_ok:
        print("  ✗ thrid 不完整：先 `git -C <submodule> lfs pull`（确保 git-lfs 已装+代理可用）")
        return 1

    # CMake 配置（DevShell）
    print("  CMake 配置（DevShell）...")
    script = (vsdevshell_prefix()
              + f"& {ps_quote(cmake)} -S {ps_quote(ALG_ROOT)} -B {ps_quote(BUILD_DIR)} "
              "-G 'Visual Studio 17 2022' -A x64; "
              "if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }; 'CONFIGURE_OK'")
    r = powershell(script, capture=True)
    out = (r.stdout or "").strip()
    if "CONFIGURE_OK" not in out:
        print(out[-2000:])
        print("  ✗ CMake 配置失败")
        return 1
    print("  ✓ CMake 配置完成")
    return 0


def compile_dlls(cmake):
    print("\n=== 4) 编译 Release ===")
    script = (vsdevshell_prefix()
              + f"& {ps_quote(cmake)} --build {ps_quote(BUILD_DIR)} --config Release -- /m; "
              "exit $LASTEXITCODE")
    log = os.path.join(BUILD_DIR, "build_release.log")
    os.makedirs(BUILD_DIR, exist_ok=True)
    r = powershell(script, capture=True)
    with open(log, "w", encoding="utf-8", errors="replace") as f:
        f.write(r.stdout or "")
    if r.returncode:
        print("  ✗ 编译失败，日志：", log)
        print((r.stdout or "")[-3000:])
        return 1
    missing = [d for d in DLLS if not os.path.isfile(os.path.join(OUT_DIR, d))]
    if missing:
        print("  ✗ 产物缺失：", ", ".join(missing))
        return 1
    print(f"  ✓ 6 个 DLL 编译完成，日志：{log}")
    return 0


def deploy_dlls():
    print("\n=== 5) 部署到 alg/output ===")
    os.makedirs(OUTPUT_DIR, exist_ok=True)
    for d in DLLS:
        src = os.path.join(OUT_DIR, d)
        if not os.path.isfile(src):
            print(f"  ✗ 缺少 {src}")
            return 1
        if os.path.abspath(src) != os.path.abspath(os.path.join(OUTPUT_DIR, d)):
            shutil.copyfile(src, os.path.join(OUTPUT_DIR, d))
        print(f"  就位 {d}")
    # libomp：构建输出里没有，从 System32 拷（系统已装 LLVM OpenMP 运行库）
    omp_dst = os.path.join(OUTPUT_DIR, OMP_DLL)
    if not os.path.isfile(omp_dst):
        cands = [os.path.join(os.environ.get("WINDIR", r"C:\Windows"), "System32", OMP_DLL)]
        for c in cands:
            if os.path.isfile(c):
                shutil.copyfile(c, omp_dst)
                print(f"  部署 {OMP_DLL}（来自 {c}）")
                break
        else:
            print(f"  ⚠ {OMP_DLL} 未找到，Shapely3DCore 加载可能失败")
    else:
        print(f"  {OMP_DLL} 已存在，跳过")
    # 第三方运行时 DLL：从子仓库 thrid 各 bin 部署（跳过 debug 版）
    n3 = 0
    for ddir in THRID_DLL_DIRS:
        for dll in glob.glob(os.path.join(ddir, "*.dll")):
            if "debug" in os.path.basename(dll).lower():
                continue
            shutil.copyfile(dll, os.path.join(OUTPUT_DIR, os.path.basename(dll)))
            n3 += 1
    print(f"  部署第三方运行时 DLL {n3} 个（thrid → output）")
    return 0


def verify(thrid, do_ctest=True):
    print("\n=== 6) 校验 ===")
    fail = 0
    print("[gen check]")
    fail |= run([sys.executable, os.path.join(TOOLS, "gen_node_json.py"), "check"],
                cwd=PROJECT_ROOT).returncode
    print("[audit 六层对账]")
    fail |= run([sys.executable, os.path.join(TOOLS, "audit_operators.py")],
                cwd=PROJECT_ROOT).returncode
    print("[真实 LoadLibrary（含依赖解析）]")
    old = os.getcwd()
    try:
        os.chdir(OUTPUT_DIR)
        ok = 0
        for d in DLLS:
            abs_p = os.path.abspath(d)
            try:
                ctypes.WinDLL(abs_p)
                print(f"  LOAD OK   {d}")
                ok += 1
            except OSError as e:
                print(f"  LOAD FAIL {d}: {str(e)[:160]}")
                fail += 1
        print(f"  成功 {ok}/{len(DLLS)}")
    finally:
        os.chdir(old)

    if do_ctest:
        print("\n=== 7) ctest（带 thrid bin 的 PATH）===")
        ctest = find_cmake()
        ctest = os.path.join(os.path.dirname(ctest), "ctest.exe") if ctest else "ctest"
        env = os.environ.copy()
        bins = [os.path.join(thrid, b) for b in THRID_BINS]
        env["PATH"] = os.pathsep.join(bins + [os.path.join(OUT_DIR), env.get("PATH", "")])
        r = run([ctest, "--test-dir", BUILD_DIR, "-C", "Release", "--output-on-failure"],
                cwd=PROJECT_ROOT, env=env)
        fail |= r.returncode
    return 0 if fail == 0 else 1


def cleanup():
    print("\n=== 清理 ===")
    if os.path.isdir(BUILD_DIR):
        shutil.rmtree(BUILD_DIR, ignore_errors=True)
        print("  build 目录已删除" if not os.path.isdir(BUILD_DIR) else "  build 删除失败")
    else:
        print("  build 目录不存在，无需清理")


def main():
    ap = argparse.ArgumentParser(description=__doc__,
                                 formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = ap.add_subparsers(dest="cmd", required=True)
    for name in ["env", "build", "deploy", "verify", "test", "clean"]:
        p = sub.add_parser(name)
        p.add_argument("--thrid", default=os.environ.get("ALG_THRID", DEFAULT_THRID),
                       help=f"第三方 SDK 路径（默认 {DEFAULT_THRID}）")
        if name == "build":
            p.add_argument("--no-pull", action="store_true", help="跳过 submodule 更新")
            p.add_argument("--no-test", action="store_true", help="跳过 ctest")
            p.add_argument("--no-clean", action="store_true", help="保留 build 目录便于调试")
    args = ap.parse_args()
    thrid = os.path.normpath(args.thrid)

    if args.cmd == "env":
        return check_env(thrid)
    if args.cmd == "clean":
        cleanup()
        return 0
    if args.cmd == "deploy":
        return deploy_dlls()
    if args.cmd == "verify":
        return verify(thrid, do_ctest=False)
    if args.cmd == "test":
        cmake = find_cmake()
        ctest = os.path.join(os.path.dirname(cmake), "ctest.exe") if cmake else "ctest"
        env = os.environ.copy()
        bins = [os.path.join(thrid, b) for b in THRID_BINS]
        env["PATH"] = os.pathsep.join(bins + [os.path.join(OUT_DIR), env.get("PATH", "")])
        return run([ctest, "--test-dir", BUILD_DIR, "-C", "Release", "--output-on-failure"],
                   cwd=PROJECT_ROOT, env=env).returncode

    # --- build 全流程 ---
    cmake = find_cmake()
    rc = check_env(thrid)
    if rc:
        return rc
    if not args.no_pull:
        rc = git_update()
        if rc:
            return rc
    rc = sync_source()
    if rc:
        return rc
    rc = prepare_build(thrid, cmake)
    if rc:
        return rc
    rc = compile_dlls(cmake)
    if rc:
        if not args.no_clean:
            print("（可用 --no-clean 保留现场排查）")
        cleanup()
        return rc
    rc = deploy_dlls()
    if rc:
        return rc
    rc = verify(thrid, do_ctest=not args.no_test)
    if not args.no_clean:
        cleanup()
    if rc:
        return rc
    print("\n✓ 一键构建完成：源码 → DLL → node.json → 校验 → 部署 全链路通过")
    return 0


if __name__ == "__main__":
    sys.exit(main())
