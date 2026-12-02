#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
一次性迁移：把 UI 代码里硬编码的 new SolidColorBrush(Color.FromRgb(...)) 替换为
ThemeService.Current.AdaptiveBrush(Color.FromRgb(...))，让历史深色色值接入主题系统。

规则：
- 只替换 Color.FromRgb 固定色值（0x..,0x..,0x..）和 Color.FromArgb 固定值；
- 跳过变量参数形式 Color.FromRgb(r,g,b)（动态色，如色带映射）；
- 跳过已经是主题调用的行；
- 只处理 UI 呈现文件（*.cs），且目标文件需能引用 ComUI.Sdk.Ui（全部插件都引用 Sdk）。

用法：
  python tools/theme_migrate.py            # dry-run，打印将改动的文件与处数
  python tools/theme_migrate.py --write    # 落盘
"""
import os, re, sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SRC = os.path.join(ROOT, "src")

# 匹配 new SolidColorBrush(Color.FromRgb(0x.., 0x.., 0x..)) 或 Color.FromArgb(固定)
PAT_BRUSH = re.compile(r"new\s+SolidColorBrush\(\s*(Color\.From(?:Rgb|Argb)\((?:0x[0-9A-Fa-f]{1,2},\s*){2,3}(?:0x[0-9A-Fa-f]{1,2}|\d+)\))\s*\)")
# 单独出现的 Color.FromRgb 固定值（作为 Foreground= 等直接赋 Color 的少见情况）暂不处理，避免误伤

def need_using(text):
    return "using ComUI.Sdk.Ui;" not in text

def main():
    write = "--write" in sys.argv
    total_files = total_hits = 0
    for dirpath, _, files in os.walk(SRC):
        for fn in files:
            if not fn.endswith(".cs"): continue
            p = os.path.join(dirpath, fn)
            text = open(p, encoding="utf-8-sig").read()
            hits = PAT_BRUSH.findall(text)
            if not hits: continue
            # 已知不需要主题化的低层：Native 互操作、日志颜色语义
            new = PAT_BRUSH.sub(lambda m: "ThemeService.Current.AdaptiveBrush(" + m.group(1) + ")", text)
            if need_using(new):
                # 插到最后一个 using 之后
                idx = new.rfind("\nusing ")
                if idx >= 0:
                    line_end = new.find("\n", idx + 1)
                    new = new[:line_end+1] + "using ComUI.Sdk.Ui;\n" + new[line_end+1:]
                else:
                    new = "using ComUI.Sdk.Ui;\n" + new
            rel = os.path.relpath(p, ROOT)
            print(f"{len(hits):3d}  {rel}")
            total_files += 1; total_hits += len(hits)
            if write:
                open(p, "w", encoding="utf-8").write(new)
    print(f"\n{'已写入' if write else 'DRY-RUN'}: {total_hits} 处 / {total_files} 文件")

if __name__ == "__main__":
    main()
