#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
sync_alg.py —— 维护「cpp 标注 ↔ alg/output node.json」一致性（薄封装 gen_node_json.py）。

目录契约（C# + alg，无 AlgProject 中间层）：
  comdll/algo/alg                     = git submodule，自包含：源码（src/ + integration/comui
                                        的 *_comui.cpp 带 @comui-node 标注）+ thrid/。
                                        标注是 node.json 的单一事实源，随源码提交进子仓库。
  comdll/algo/alg/output              = 部署目录（与顶层 CMakeLists.txt 同级，alg/.gitignore 忽略）：
                                        node.json（本脚本从标注生成）+ 编译 DLL + 第三方 DLL
                                        （build_alg.py deploy 部署）。C# 宿主从这里读。
  子仓库自带的 integration/comui/*.node.json 仅作参考，不直接使用。

历史说明：旧架构有 comdll/algo/AlgProject 运行时目录（源码快照 + 本地标注），已于 2026-12-01
废弃——标注已迁回子仓库 cpp，node.json 直接生成到 alg/output，源码不再需要本地副本。

职责：
  1. 从子仓库 cpp 的 @comui-node 标注重新生成 node.json 到 alg/output（gen --write）。
  2. 一致性校验（check）：标注 ↔ node.json ↔ source.files 引用存在性。
  若 alg 上游新增了导出函数而无标注，check 会报"导出函数无标注"，提示人工在 cpp 补标注。

用法：
  python tools/sync_alg.py init                   # 首次初始化 submodule（浅克隆 + 稀疏检出）
  python tools/sync_alg.py status                 # dry-run：显示将生成的变化
  python tools/sync_alg.py sync --write           # 从标注重建 node.json 到 output + 校验
  python tools/sync_alg.py sync --write --skip-json   # 只做 submodule 检查，不重建

注意：
  - init 封装了「先 no-checkout 注册 → 设稀疏检出 → 再 checkout」的顺序；
    直接 git submodule update --init 会 checkout 全部文件（含 thrid/ 2 万个），慢但也能用。
  - 若本机需要代理，init 前先设置 git 全局代理；或 init 后手动给 submodule 配 http.proxy。"""
import argparse
import os
import subprocess
import sys

PROJECT_ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SUBMODULE = os.path.join(PROJECT_ROOT, "comdll", "algo", "alg")
GEN_SCRIPT = os.path.join(PROJECT_ROOT, "tools", "gen_node_json.py")


def run_gen(subcmd, extra=()):
    cmd = [sys.executable, GEN_SCRIPT, subcmd, *extra]
    print("  $", " ".join(cmd))
    r = subprocess.run(cmd, cwd=PROJECT_ROOT)
    return r.returncode


def do_init():
    """初始化 submodule：no-checkout 注册 → 稀疏检出 → checkout，避免下载 thrid/ 2 万文件。"""
    cmds = [
        ["git", "submodule", "init", "comdll/algo/alg"],
        ["git", "-C", SUBMODULE, "config", "remote.origin.promisor", "true"],
        ["git", "-C", SUBMODULE, "config", "remote.origin.partialclonefilter", "blob:none"],
        ["git", "-C", SUBMODULE, "sparse-checkout", "init", "--cone"],
        ["git", "-C", SUBMODULE, "sparse-checkout", "set", "src", "integration/comui", "tests", "thrid"],
        ["git", "-C", SUBMODULE, "checkout", "main"],
    ]
    for cmd in cmds:
        print("$", " ".join(cmd))
        r = subprocess.run(cmd, cwd=PROJECT_ROOT)
        if r.returncode:
            print("✗ 命令失败，init 中止。若 submodule 目录已存在但内容不对，"
                  "可先 git submodule deinit -f comdll/algo/alg 后重试。")
            return r.returncode
    print("\n✓ submodule 初始化完成（src/ + integration/comui/ + tests/ + thrid/）。")
    return 0


def main():
    ap = argparse.ArgumentParser(description=__doc__,
                                 formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = ap.add_subparsers(dest="cmd", required=True)
    sub.add_parser("init", help="首次初始化 submodule（浅克隆 + 稀疏检出）")
    sub.add_parser("status", help="dry-run：显示 node.json 将发生的变化（只读）")
    ps = sub.add_parser("sync", help="从 cpp 标注重建 node.json 到 alg/output 并校验")
    ps.add_argument("--write", action="store_true", help="落盘（默认 dry-run）")
    ps.add_argument("--skip-json", action="store_true", help="跳过 node.json 重建")
    args = ap.parse_args()

    if args.cmd == "init":
        return do_init()

    if not os.path.exists(os.path.join(SUBMODULE, ".git")):
        print(f"✗ submodule 未初始化：{SUBMODULE}")
        print("  先执行：python tools/sync_alg.py init")
        return 2

    print("submodule HEAD: ", end="")
    r = subprocess.run(["git", "-C", SUBMODULE, "log", "-1", "--format=%h %ad %s",
                        "--date=short"], capture_output=True, text=True)
    print(r.stdout.strip() or "(未知)")

    if args.skip_json:
        print("--skip-json：跳过 node.json 重建。")
        return 0

    print("\n=== 标注 → alg/output node.json ===")
    if args.cmd == "status" or not args.write:
        print("[1/2] gen（dry-run）")
        rc1 = run_gen("gen")
        rc2 = 0
    else:
        print("[1/2] gen --write")
        rc1 = run_gen("gen", ("--write",))
        print("\n[2/2] check：一致性校验")
        rc2 = run_gen("check")
    if rc1 or rc2:
        print("\n⚠ 有报错，请按上面输出处理（新增算子需人工在 cpp 写标注后重跑 sync）。")
        return 1
    print("\n✓ node.json 与 cpp 标注一致。")
    return 0


if __name__ == "__main__":
    sys.exit(main())
