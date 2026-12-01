using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia.Controls;
using ComUI.Domain.IO;
using ComUI.Sdk;
using ComUI.Plugin.Cloud3D.Workbench;
using OpenTK.Mathematics;

namespace ComUI.Plugin.Cloud3D;

/// <summary>
/// 工具执行器（B4 第三刀，自 Cloud3DView 迁出）：提取/剔除、盒裁剪、变换、平面分割、法线估计、
/// 高度图、质心对齐、随机下采样、离群点滤波、合并、体素抽稀、导入、导出、算子直调（RunToolOp）
/// 与参数对话框编排（ToolParamDialog 10 处调用点随工具体迁移）。
/// 构造吃 ICloudWorkbenchView（= ICloudWorkbench 的过渡期最小扩展，蓝图 §3.4）：状态栏/重绘经工作台
/// 契约（SetStatus/RequestDraw/Render），实体集经 Document 读写、相机等 View 拥有状态经过渡面读写。
/// 渲染器具体类零接触（渲染面经 IRenderBridge）。
/// D3a 命令接线：Extract/Transform/AddToolEntity 三路经 Document.Apply（ExtractSelectionCmd/TransformEntityCmd/
/// AddEntityCmd）——派生提取不入历史（现行为），变换/工具产出入历史（=原快照压栈语义）。
/// D3c 单账本化（2026-11-23）：实体来源=Document.Entities/Document.Find（EntityView）；
/// 盒裁/质心对齐收编为命令路径（AddEntityCmd/TransformEntityCmd 供能——Changed 事件链统一渲染/树跟随）；
/// 工具读数（揭示点数）经 RevealedPoints（上传游标）。渲染器直调余量清零。
/// 方法名与 Cloud3DView 时代锚点 1:1（grep 可追溯）；守卫文案逐字保留。
/// 键盘分发仍归 View（45 键位表冻结），case 分支改调本类。
/// </summary>
internal sealed class CloudToolRunner : IDisposable
{
    private readonly ICloudWorkbenchView _wb;
    private readonly CloudToolOps _tools = new();    // 算子工具 invoker（原生库句柄，Dispose 释放）
    private int _toolSeq;                            // 工具产出实体序号（自 View 迁入）
    private (float[] Heights, bool[] Mask, int W, int H, double MinX, double MinY, double SpanX, double SpanY)? _rasterMeta;   // 最近一次栅格化元数据（CSV 导出用）

    public CloudToolRunner(ICloudWorkbenchView workbench)
    {
        ArgumentNullException.ThrowIfNull(workbench);
        _wb = workbench;
    }

    // ==================== 工具：提取/剔除 ====================

    /// <summary>按当前框选选区生成新点云实体：keepInside=true 取选中点（提取），false 取未选中点（剔除框内=保留框外）。
    /// 按 EffStride 采样语义（与框选一致）；每个来源实体各出一个新实体（变换/样式随源复制，渲染即所见）。
    /// D3a 命令接线：ExtractSelectionCmd（§3.5 派生命令，默认现行为=不入 Undo）Do=从文档实体帧+选区烘焙新帧插入；
    /// Changed(Added) → OnDocumentChanged → 映射表 UploadFrame 渲染跟随 + 树刷新广播（D3c 单账本）。</summary>
    internal void ExtractSelected(bool keepInside)
    {
        var sources = _wb.Document.Entities.Where(c => (c.Selection?.Count ?? 0) > 0 && _wb.RevealedPoints(c.Id) > 0).ToList();
        if (sources.Count == 0)
        {
            _wb.SetStatus("提取/剔除需要先框选：Ctrl+左键拖拽框选后重试");
            return;
        }

        var created = new List<string>();
        foreach (var c in sources)
        {
            var id = $"{c.Id}·{(keepInside ? "提取" : "剔除")}#{_toolSeq++}";
            try
            {
                var cmd = new ExtractSelectionCmd(c.Id, keepInside, _wb.EffStride, _wb.RevealedPoints(c.Id), id);
                _wb.Document.Apply(cmd, recordHistory: false);   // 派生命令：只 Do+Changed，不入历史（现行为）
                created.Add($"{id}({cmd.ExtractedCount:N0})");
            }
            catch (InvalidOperationException)
            {
                _toolSeq--;                     // 空输出（对齐现行为 keep.Count==0 continue：序号不消耗）
            }
        }

        _wb.ClearSelection();
        _wb.SetStatus(created.Count > 0
            ? $"{(keepInside ? "提取框内" : "剔除框内")}完成：{string.Join("、", created)}"
            : "选区内无可保留的点");
        _wb.RequestDraw();
    }

    // ==================== 工具：盒裁剪 / 算子菜单 / 工具产出落库 ====================

    /// <summary>盒裁剪工具：轴对齐包围盒（实体局部坐标）保留盒内/盒外点为新实体。纯本地数学（不走 DLL）。
    /// D3c 收编：产出改走 AddToolEntity→AddEntityCmd 命令路径（Changed(Added) 统一渲染/树跟随——
    /// 原 SetCloud+账本直改样式+镜像挂钩+渲染桥直调四段摘除；不入撤销历史=现行为）。</summary>
    internal async void BoxCropTool()
    {
        var src = _wb.Document.Entities.FirstOrDefault(c => (c.Selection?.Count ?? 0) > 0 && _wb.RevealedPoints(c.Id) > 0)
                  ?? _wb.Document.Entities.FirstOrDefault(c => _wb.IsEntityVisible(c.Id) && _wb.RevealedPoints(c.Id) > 0)
                  ?? _wb.Document.Entities.FirstOrDefault(c => _wb.RevealedPoints(c.Id) > 0);
        if (src is null) { _wb.SetStatus("盒裁剪需要先有加载完成的点云实体"); return; }

        var b = src.Frame.Bounds.Min;
        var bx = src.Frame.Bounds.Max;
        var boxOp = new CloudToolOps.ToolOp
        {
            Id = "tool.boxcrop",
            Name = $"盒裁剪 · {src.Id}",
            Description = "轴对齐盒裁剪（实体局部坐标；已预填当前包围盒）：保留盒内或盒外点为新实体",
            DllPath = "", Entry = "",
            Params = new[]
            {
                new CloudToolOps.ToolParam { Name = "min_x", Label = "最小 X", Type = "number", Default = b.X.ToString("F3", CultureInfo.InvariantCulture) },
                new CloudToolOps.ToolParam { Name = "min_y", Label = "最小 Y", Type = "number", Default = b.Y.ToString("F3", CultureInfo.InvariantCulture) },
                new CloudToolOps.ToolParam { Name = "min_z", Label = "最小 Z", Type = "number", Default = b.Z.ToString("F3", CultureInfo.InvariantCulture) },
                new CloudToolOps.ToolParam { Name = "max_x", Label = "最大 X", Type = "number", Default = bx.X.ToString("F3", CultureInfo.InvariantCulture) },
                new CloudToolOps.ToolParam { Name = "max_y", Label = "最大 Y", Type = "number", Default = bx.Y.ToString("F3", CultureInfo.InvariantCulture) },
                new CloudToolOps.ToolParam { Name = "max_z", Label = "最大 Z", Type = "number", Default = bx.Z.ToString("F3", CultureInfo.InvariantCulture) },
                new CloudToolOps.ToolParam { Name = "keep_outside", Label = "保留盒外", Type = "bool", Default = "false", Description = "勾选 = 保留盒外点（剔除盒内）；不勾 = 保留盒内点" },
            },
        };

        var win = _wb.HostWindow;
        ToolParamResult? res;
        try { res = await ToolParamDialog.ShowAsync(win, boxOp); }
        catch (Exception ex) { _wb.SetStatus($"工具对话框打开失败：{ex.Message}"); return; }
        if (res is null) return;   // 豁免：取消=用户意图，无需反馈（W4 审计）

        double Get(string name) => Convert.ToDouble(res.Values[Array.FindIndex(boxOp.Params, p => p.Name == name)], CultureInfo.InvariantCulture);
        bool keepInside = Convert.ToBoolean(res.Values[^1]) == false;   // keep_outside 取反
        int loaded = _wb.RevealedPoints(src.Id);
        var keep = CloudToolOps.SelectBoxInterior(src.Frame.Xyz, loaded,
            Get("min_x"), Get("min_y"), Get("min_z"), Get("max_x"), Get("max_y"), Get("max_z"),
            keepInside);
        if (keep.Count == 0) { _wb.SetStatus("盒内/盒外无可保留的点（检查盒范围）"); return; }

        var pts = new float[keep.Count * 3];
        for (int k = 0; k < keep.Count; k++)
        {
            pts[k * 3] = src.Frame.Xyz[keep[k] * 3];
            pts[k * 3 + 1] = src.Frame.Xyz[keep[k] * 3 + 1];
            pts[k * 3 + 2] = src.Frame.Xyz[keep[k] * 3 + 2];
        }
        byte[]? col = null;
        if (src.Frame.ColorRgb is not null)
        {
            col = new byte[keep.Count * 3];
            for (int k = 0; k < keep.Count; k++)
            {
                col[k * 3] = src.Frame.ColorRgb[keep[k] * 3];
                col[k * 3 + 1] = src.Frame.ColorRgb[keep[k] * 3 + 1];
                col[k * 3 + 2] = src.Frame.ColorRgb[keep[k] * 3 + 2];
            }
        }

        var id = $"{src.Id}·盒裁#{_toolSeq++}";
        AddToolEntity(id, new CloudPayload { Id = src.Id, Count = keep.Count, Points = pts, ColorsRgb = col, Source = "工具" }, src,
            recordHistory: false);   // 盒裁=原 SetCloud 路径（非撤销，现行为保持）
        _wb.SetStatus($"盒裁剪完成：{id}({keep.Count:N0} 点，{(keepInside ? "盒内" : "盒外")})");
        _wb.RequestDraw();
    }

    /// <summary>算子工具菜单：每次打开从算子库目录重扫（alg 侧更新即时可见）。</summary>
    internal ContextMenu BuildToolMenu()
    {
        var dir = ResolveAlgDir();
        var ops = CloudToolOps.LoadFromDir(dir, m => _wb.SetStatus(m));
        var menu = new ContextMenu();
        if (ops.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = "（算子库无可用 Point3D 算子）", IsEnabled = false });
            return menu;
        }
        foreach (var op in ops)
        {
            var item = new MenuItem
            {
                Header = op.Name,
                Tag = op,
            };
            if (!string.IsNullOrWhiteSpace(op.Description)) ToolTip.SetTip(item, op.Description);
            item.Click += (_, _) => RunToolOp(op);
            menu.Items.Add(item);
        }
        return menu;
    }

    /// <summary>算子部署目录：alg 子仓库 output（插件目录 comdll/ui/Cloud3D → 仓库根 → comdll）。
    /// node.json（cpp 标注生成）与 DLL/第三方 DLL 均部署于此，与顶层 CMakeLists.txt 同级。</summary>
    private static string ResolveAlgDir()
    {
        var pluginDir = AppContext.BaseDirectory;                       // …/comdll/ui/Cloud3D/
        var root = System.IO.Path.GetFullPath(System.IO.Path.Combine(pluginDir, "..", "..", ".."));
        return System.IO.Path.Combine(root, "comdll", "algo", "alg", "output");
    }

    /// <summary>工具产出实体的通用落库（D3a 命令接线，D3c 单账本）：文档实体=零拷贝 Wrap 载荷帧 +
    /// 源样式/变换复制（渲染即所见，视角不重置）；AddEntityCmd 默认入命令历史（=原 PushAddUndo 语义：
    /// Ctrl+Z 删除该实体）；Changed(Added) → OnDocumentChanged（上传计时器/树刷新）→ 映射表 UploadFrame
    /// 渲染跟随——一步 Apply 供能全链。internal：命令生产路径 fake 测试直调（D3 派工条款 5）。</summary>
    internal void AddToolEntity(string id, CloudPayload p, EntityView? styleFrom, bool recordHistory = true)
    {
        if (p.Count <= 0 || p.Points.Length < p.Count * 3) return;   // 对齐原 SetCloud 入库守卫（无效载荷=不落库）
        var frame = CloudFrames.BuildFrame(p.Count, p.Points, p.ColorsRgb);   // 零拷贝 Wrap（载荷不可变约定）
        var ev = new EntityView(id, frame, p.Source ?? "工具");
        if (styleFrom is not null)
        {
            ev.Transform = (double[])styleFrom.Transform.Clone();
            ev.Style.ColorMode = styleFrom.Style.ColorMode;
            ev.Style.PointSize = styleFrom.Style.PointSize;
            ev.Style.SingleColor = styleFrom.Style.SingleColor;
        }
        _wb.Document.Apply(new AddEntityCmd(ev, $"新建「{id}」"), recordHistory);
    }

    // ==================== 工具：变换 / 平面分割 ====================

    /// <summary>变换工具：平移/绕 Z 旋转/缩放/镜像叠加到实体当前变换（原点=实体局部原点；可多次叠加）。</summary>
    internal async void TransformTool()
    {
        var src = _wb.WorkingEntity;
        if (src is null) { _wb.SetStatus("变换工具需要先有加载完成的点云实体"); return; }
        var op = new CloudToolOps.ToolOp
        {
            Id = "tool.xform", Name = $"变换 · {src.Id}",
            Description = "把平移/绕 Z 旋转/统一缩放/镜像叠加到实体当前变换（多次调用可累乘；数据树详情区可看 4×4 矩阵）",
            DllPath = "", Entry = "",
            Params = new[]
            {
                new CloudToolOps.ToolParam { Name = "translate_x", Label = "平移 X", Type = "number", Default = "0" },
                new CloudToolOps.ToolParam { Name = "translate_y", Label = "平移 Y", Type = "number", Default = "0" },
                new CloudToolOps.ToolParam { Name = "translate_z", Label = "平移 Z", Type = "number", Default = "0" },
                new CloudToolOps.ToolParam { Name = "rotate_x", Label = "绕X旋转(度)", Type = "number", Default = "0", Min = -360, Max = 360 },
                new CloudToolOps.ToolParam { Name = "rotate_y", Label = "绕Y旋转(度)", Type = "number", Default = "0", Min = -360, Max = 360 },
                new CloudToolOps.ToolParam { Name = "rotate_z", Label = "绕Z旋转(度)", Type = "number", Default = "0", Min = -360, Max = 360 },
                new CloudToolOps.ToolParam { Name = "scale_x", Label = "缩放 X", Type = "number", Default = "1", Min = 0.001, Max = 10000 },
                new CloudToolOps.ToolParam { Name = "scale_y", Label = "缩放 Y", Type = "number", Default = "1", Min = 0.001, Max = 10000 },
                new CloudToolOps.ToolParam { Name = "scale_z", Label = "缩放 Z", Type = "number", Default = "1", Min = 0.001, Max = 10000 },
                new CloudToolOps.ToolParam { Name = "mirror_x", Label = "镜像 X", Type = "bool", Default = "false" },
                new CloudToolOps.ToolParam { Name = "mirror_y", Label = "镜像 Y", Type = "bool", Default = "false" },
                new CloudToolOps.ToolParam { Name = "mirror_z", Label = "镜像 Z", Type = "bool", Default = "false" },
                new CloudToolOps.ToolParam { Name = "reset_first", Label = "先重置变换", Type = "bool", Default = "false", Description = "勾选 = 忽略实体当前变换，从单位阵开始叠加（恢复原始坐标）" },
            },
        };
        var win = _wb.HostWindow;
        ToolParamResult? res;
        try { res = await ToolParamDialog.ShowAsync(win, op); }
        catch (Exception ex) { _wb.SetStatus($"工具对话框打开失败：{ex.Message}"); return; }
        if (res is null) return;   // 豁免：取消=用户意图，无需反馈（W4 审计）
        ApplyTransformResult(src, res);   // 对话框后核心（internal 接缝，fake 测试边界——D3 派工条款 5）
    }

    /// <summary>变换应用核心（TransformTool 对话框后段，internal 供 fake 测试直调）：全默认检测 →
    /// ComposeTransform → TransformEntityCmd 入文档命令历史（D3a 命令接线：Do=文档变换；
    /// Changed(Transformed) → 映射表 ApplyTransform 渲染跟随 + 树刷新广播——原直改/镜像挂钩/
    /// CloudUndo 快照压栈摘除；D3c：手动 CloudsChanged 触发摘除，广播供能）。before 矩阵由命令 Do
    /// 自捕获（Undo=恢复 before）。</summary>
    internal void ApplyTransformResult(EntityView src, ToolParamResult res)
    {
        double v(int i) => Convert.ToDouble(res!.Values[i], CultureInfo.InvariantCulture);
        bool bv(int i) => Convert.ToBoolean(res!.Values[i]);
        // 全默认检测按索引直接判定（0-2=平移 0、3-5=旋转 0、6-8=缩放 1）
        bool changed = false;
        for (int i = 0; i < 9 && !changed; i++)
        {
            double expect = i < 3 ? 0 : i < 6 ? 0 : 1;
            if (Math.Abs(v(i) - expect) > 1e-9) changed = true;
        }
        if (!changed && !bv(9) && !bv(10) && !bv(11) && !bv(12))
        {
            _wb.SetStatus("变换未改动（全默认值）");
            return;
        }
        try
        {
            var newXform = CloudToolOps.ComposeTransform(src.Transform,
                v(0), v(1), v(2), v(3), v(4), v(5), v(6), v(7), v(8), bv(9), bv(10), bv(11), bv(12));
            _wb.Document.Apply(new TransformEntityCmd(src.Id, newXform, $"变换「{src.Id}」"));
            _wb.RequestDraw();
            _wb.SetStatus($"变换已应用：{src.Id}（平移 ({v(0):F3}, {v(1):F3}, {v(2):F3}) · 旋转 ({v(3):F1}, {v(4):F1}, {v(5):F1})° · 缩放 ({v(6):F3}, {v(7):F3}, {v(8):F3}){(bv(9) ? " · 镜像X" : "")}{(bv(10) ? " · 镜像Y" : "")}{(bv(11) ? " · 镜像Z" : "")}{(bv(12) ? " · 已重置" : "")}）");
        }
        catch (Exception ex) { _wb.SetStatus($"变换失败：{ex.Message}"); }
    }

    /// <summary>平面分割工具：RANSAC 提取最大平面——平面点集/残差各成新实体（基面提取、去背景常用）。</summary>
    internal async void RansacTool()
    {
        var src = _wb.WorkingEntity;
        if (src is null) { _wb.SetStatus("此工具需要先有加载完成的点云实体"); return; }
        int loaded = _wb.RevealedPoints(src.Id);
        if (loaded > 20_000_000)
        {
            _wb.SetStatus($"平面分割迭代成本 O(次数×点数)——当前 {loaded:N0} 点太大，请先 🎲 抽稀（建议 ≤2000 万）");
            return;
        }
        var diag = src.Frame.Bounds.Diagonal.Length;
        var op = new CloudToolOps.ToolOp
        {
            Id = "tool.ransac", Name = $"平面分割 · {src.Id}",
            Description = "RANSAC 提取最大平面：平面点集/残差点集各成新实体（基面提取/去背景）。距离阈值=点到平面的判内距离；迭代越多越稳",
            DllPath = "", Entry = "",
            Params = new[]
            {
                new CloudToolOps.ToolParam { Name = "dist", Label = "距离阈值", Type = "number", Default = Math.Max(0.01, diag * 0.002).ToString("F4", CultureInfo.InvariantCulture), Min = 1e-6 },
                new CloudToolOps.ToolParam { Name = "iterations", Label = "迭代次数", Type = "int", Default = "200", Min = 1, Max = 5000 },
                new CloudToolOps.ToolParam { Name = "rounds", Label = "分割轮数", Type = "int", Default = "1", Min = 1, Max = 20, Description = "逐轮在残差上继续提取最大平面（多基面场景）——每轮平面各成一个实体" },
            },
        };
        var win = _wb.HostWindow;
        ToolParamResult? res;
        try { res = await ToolParamDialog.ShowAsync(win, op); }
        catch (Exception ex) { _wb.SetStatus($"工具对话框打开失败：{ex.Message}"); return; }
        if (res is null) return;   // 豁免：取消=用户意图，无需反馈（W4 审计）
        double dist = Convert.ToDouble(res.Values[0], CultureInfo.InvariantCulture);
        int iters = Convert.ToInt32(res.Values[1], CultureInfo.InvariantCulture);
        int rounds = Convert.ToInt32(res.Values[2], CultureInfo.InvariantCulture);
        try
        {
            var payload = new CloudPayload { Id = src.Id, Count = loaded, Points = src.Frame.Xyz, ColorsRgb = src.Frame.ColorRgb, Source = src.Source };
            _wb.SetStatus($"平面分割执行中…（{loaded:N0} 点 × {iters} 迭代 × {rounds} 轮）");
            var created = new List<string>();
            int inlierTotal = 0;
            var restOut = payload;
            await Task.Run(() =>
            {
                var cur = payload;
                for (int r = 0; r < rounds; r++)
                {
                    if (cur.Count < 50) break;   // 剩余太少不再分割
                    var (pl, rs, il) = CloudPointIO.RansacPlaneSplit(cur, dist, iters);
                    inlierTotal += il;
                    var idP = $"平面{r + 1}#{_toolSeq++}";
                    var plLocal = pl;
                    created.Add($"{idP}({plLocal.Count:N0})");
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => AddToolEntity(idP, plLocal, src));
                    cur = rs;
                }
                restOut = cur;
            });
            var idR = $"残差#{_toolSeq++}";
            AddToolEntity(idR, restOut, src);
            _wb.SetStatus($"平面分割完成：{created.Count} 个平面 {string.Join("、", created)}｜残差 {restOut.Count:N0} 点（{idR}）｜内点合计占比 {100.0 * inlierTotal / loaded:F1}%");
            _wb.RequestDraw();
        }
        catch (Exception ex) { _wb.SetStatus($"平面分割失败：{ex.Message}"); }
    }

    // ==================== 工具：法线 / 高度图 ====================

    /// <summary>法线估计+光照：半径邻域 PCA → 逐点法线上传显存 → 实体光照开关（toggle：已有法线时仅切光照）。
    /// D3c：法线=渲染域派生数据（VBO 直传 + 光照开关，原账本字段直写+镜像帧重建摘除——避免整帧重上传回归；
    /// 重发保留经桥实现自渲染域读回）。</summary>
    internal async void NormalsTool()
    {
        var src = _wb.WorkingEntity;
        if (src is null) { _wb.SetStatus("法线估计需要先有加载完成的点云实体"); return; }
        int loaded = _wb.RevealedPoints(src.Id);
        if (loaded > 10_000_000)
        {
            _wb.SetStatus($"法线估计邻域查询成本高——当前 {loaded:N0} 点太大，请先 🎲 抽稀（建议 ≤1000 万）");
            return;
        }
        // 已有法线：先给关闭光照的出口（toggle）
        if (_wb.TryGetEntityNormals(src.Id, out _))
        {
            // toggle：无法读回实体 Lit——用计数翻转：直接切关闭
            _wb.SetEntityLit(src.Id, false);
            _wb.RequestDraw();
            _wb.SetStatus($"光照已关闭（法线保留，{loaded:N0} 点）——再点 🧮 重新计算或改半径");
            // 注意：连续点击会再次重算——第二次点击起视为重算入口
        }
        var diag = src.Frame.Bounds.Diagonal.Length;
        var op = new CloudToolOps.ToolOp
        {
            Id = "tool.normals", Name = $"法线估计 · {src.Id}",
            Description = "半径邻域 PCA 逐点法线（朝向统一朝 +Y）→ Lambert 光照显示（立体感）。半径默认=包围盒对角 0.5% 自适应；大数据先抽稀",
            DllPath = "", Entry = "",
            Params = new[]
            {
                new CloudToolOps.ToolParam { Name = "radius", Label = "邻域半径", Type = "number", Default = Math.Max(0.01, diag * 0.005).ToString("F4", CultureInfo.InvariantCulture), Min = 1e-6 },
            },
        };
        var win = _wb.HostWindow;
        ToolParamResult? res;
        try { res = await ToolParamDialog.ShowAsync(win, op); }
        catch (Exception ex) { _wb.SetStatus($"工具对话框打开失败：{ex.Message}"); return; }
        if (res is null) return;   // 豁免：取消=用户意图，无需反馈（W4 审计）
        double radius = Convert.ToDouble(res.Values[0], CultureInfo.InvariantCulture);
        try
        {
            var payload = new CloudPayload { Id = src.Id, Count = loaded, Points = src.Frame.Xyz, ColorsRgb = src.Frame.ColorRgb, Source = src.Source };
            _wb.SetStatus($"法线估计执行中…（{loaded:N0} 点）");
            var normals = await Task.Run(() => CloudNormals.Compute(payload.Points, payload.Count, radius));
            _wb.SetEntityNormals(src.Id, normals);
            _wb.SetEntityLit(src.Id, true);
            _wb.RequestDraw();
            _wb.SetStatus($"法线估计完成：{loaded:N0} 点法线已上传，光照模式开启（🧮 再点可关闭/重算）");
        }
        catch (Exception ex) { _wb.SetStatus($"法线估计失败：{ex.Message}"); }
    }

    /// <summary>高度图工具：点云按 XY 网格聚合高度统计 → jet 着色 ImagePayload → 总线 image/stitched → 2D 工作台联动显示。</summary>
    internal async void HeightMapTool()
    {
        var src = _wb.WorkingEntity;
        if (src is null) { _wb.SetStatus("高度图需要先有加载完成的点云实体"); return; }
        var op = new CloudToolOps.ToolOp
        {
            Id = "tool.heightmap", Name = $"高度图 · {src.Id}",
            Description = "点云按 XY 网格聚合高度（顶面 max）→ jet 色带高度图 → 发布到 2D 工作台联动显示。分辨率越大越精细",
            DllPath = "", Entry = "",
            Params = new[]
            {
                new CloudToolOps.ToolParam { Name = "grid_w", Label = "横向网格数", Type = "int", Default = "512", Min = 16, Max = 4096 },
                new CloudToolOps.ToolParam { Name = "export_csv", Label = "导出高度CSV", Type = "bool", Default = "false", Description = "同时把网格高度导出为 CSV（每行 row,col,x,y,z，供第三方算法）" },
                new CloudToolOps.ToolParam { Name = "export_png", Label = "导出高度PNG", Type = "bool", Default = "false", Description = "同时把高度图保存为 PNG 文件" },
            },
        };
        var win = _wb.HostWindow;
        ToolParamResult? res;
        try { res = await ToolParamDialog.ShowAsync(win, op); }
        catch (Exception ex) { _wb.SetStatus($"工具对话框打开失败：{ex.Message}"); return; }
        if (res is null) return;   // 豁免：取消=用户意图，无需反馈（W4 审计）
        int gridW = Convert.ToInt32(res.Values[0], CultureInfo.InvariantCulture);
        bool exportCsv = Convert.ToBoolean(res.Values[1]);
        bool exportPng = Convert.ToBoolean(res.Values[2]);
        try
        {
            var payload = new CloudPayload { Id = src.Id, Count = _wb.RevealedPoints(src.Id), Points = src.Frame.Xyz, ColorsRgb = src.Frame.ColorRgb, Source = src.Source };
            _wb.SetStatus($"高度图生成中…（{_wb.RevealedPoints(src.Id):N0} 点）");
            var meta = await Task.Run(() =>
            {
                // 网格高度按实体 XY 纵横比自动配 H（保证格子近正方）
                double spanx = Math.Max(src.Frame.Bounds.Max.X - src.Frame.Bounds.Min.X, 1e-9);
                double spany = Math.Max(src.Frame.Bounds.Max.Y - src.Frame.Bounds.Min.Y, 1e-9);
                int gridH = Math.Max(16, Math.Min(4096, (int)Math.Round(gridW * spany / spanx)));
                var (heights, mask, w, h, minx, miny, spanx2, spany2, zmin, zmax) = CloudRaster.RasterizeHeight(payload, gridW, gridH, "max");
                _rasterMeta = (heights, mask, w, h, minx, miny, spanx2, spany2);
                return CloudRaster.ToImage(heights, mask, w, h, zmin, zmax, $"{src.Id}·高度图");
            });
            _wb.Bus.Publish(BusTopics.ImageStitched, meta);   // 2D 工作台订阅 image/stitched → 自动显示
            _wb.SetStatus($"高度图已生成并发布：{meta.Width}×{meta.Height}（切换到 2D 工作台查看）");

            if (exportPng)
            {
                var topPng = _wb.HostWindow;
                if (topPng is not null)
                {
                    var pngFile = await topPng.StorageProvider.SaveFilePickerAsync(new Avalonia.Platform.Storage.FilePickerSaveOptions
                    {
                        Title = "导出高度图 PNG",
                        SuggestedFileName = $"{src.Id}·高度图",
                        DefaultExtension = "png",
                        FileTypeChoices = new[] { new Avalonia.Platform.Storage.FilePickerFileType("PNG 图像") { Patterns = new[] { "*.png" } } },
                    });
                    if (pngFile is not null)
                    {
                        var pngPath = pngFile.Path.LocalPath;
                        await Task.Run(() =>
                        {
                            using var bmp = new Avalonia.Media.Imaging.WriteableBitmap(
                                new Avalonia.PixelSize(meta.Width, meta.Height), new Avalonia.Vector(96, 96),
                                Avalonia.Platform.PixelFormats.Bgra8888, Avalonia.Platform.AlphaFormat.Opaque);
                            using var fb = bmp.Lock();
                            System.Runtime.InteropServices.Marshal.Copy(meta.PixelsBgra, 0, fb.Address, meta.PixelsBgra.Length);
                            using var fs2 = System.IO.File.Create(pngPath);
                            bmp.Save(fs2);
                        });
                        _wb.SetStatus($"高度图 PNG 已导出：{System.IO.Path.GetFileName(pngPath)}");
                    }
                }
            }

            if (exportCsv)
            {
                var top = _wb.HostWindow;
                if (top is not null)
                {
                    var file = await top.StorageProvider.SaveFilePickerAsync(new Avalonia.Platform.Storage.FilePickerSaveOptions
                    {
                        Title = "导出高度网格 CSV（row,col,x,y,z）",
                        SuggestedFileName = $"{src.Id}·高度网格",
                        DefaultExtension = "csv",
                    });
                    if (file is not null)
                    {
                        var (heights, mask, w, h, minx, miny, spanx, spany) = _rasterMeta!.Value;
                        var csvPath = file.Path.LocalPath;
                        await Task.Run(() =>
                        {
                            using var wtr = new System.IO.StreamWriter(csvPath);
                            wtr.WriteLine("row,col,x,y,z");
                            for (int gy = 0; gy < h; gy++)
                                for (int gx = 0; gx < w; gx++)
                                {
                                    int idx = gy * w + gx;
                                    if (!mask[idx]) continue;
                                    double cx = minx + (gx + 0.5) * spanx / w;
                                    double cy = miny + (gy + 0.5) * spany / h;
                                    wtr.WriteLine(FormattableString.Invariant($"{gy},{gx},{cx:F4},{cy:F4},{heights[idx]:F4}"));
                                }
                        });
                        _wb.SetStatus($"高度网格 CSV 已导出：{System.IO.Path.GetFileName(csvPath)}");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _wb.SetStatus($"高度图生成失败：{ex.Message}");
        }
    }

    // ==================== 工具：质心对齐 ====================

    /// <summary>质心对齐（CloudCompare Match centers）：移动实体平移到基准实体质心重合（世界坐标差直接加到平移分量）。
    /// D3c 收编：变换直改改经 TransformEntityCmd（recordHistory:false=现行为非撤销路径）供能——
    /// Changed(Transformed) → 映射表 ApplyTransform 渲染跟随 + 树刷新广播（原账本就地元素改+镜像挂钩+
    /// 渲染桥直调+手动刷新四段摘除）。</summary>
    internal async void MatchCentersTool()
    {
        var visible = _wb.Document.Entities.Where(c => _wb.IsEntityVisible(c.Id) && _wb.RevealedPoints(c.Id) > 0).ToList();
        if (visible.Count < 2)
        {
            _wb.SetStatus("质心对齐需要两个可见的已加载实体（基准/被移动）");
            return;
        }
        var sel = _wb.Document.Entities.FirstOrDefault(c => (c.Selection?.Count ?? 0) > 0 && _wb.RevealedPoints(c.Id) > 0);
        var choices = visible.Select(c => c.Id).ToList();
        var movDefault = sel?.Id ?? choices[1];
        var op = new CloudToolOps.ToolOp
        {
            Id = "tool.matchcenters", Name = "质心对齐",
            Description = "把移动实体的质心平移到基准实体质心重合（只平移不旋转——粗配准第一步；之后可用 🔗 点对配准/⚙ ICP 精化）",
            DllPath = "", Entry = "",
            Params = Array.Empty<CloudToolOps.ToolParam>(),
            CloudInputs = 2,
        };
        var win = _wb.HostWindow;
        ToolParamResult? res;
        try { res = await ToolParamDialog.ShowAsync(win, op, cloudChoices: choices, preselect: (movDefault, choices.FirstOrDefault(c => c != movDefault))); }
        catch (Exception ex) { _wb.SetStatus($"工具对话框打开失败：{ex.Message}"); return; }
        if (res is null) return;   // 豁免：取消=用户意图，无需反馈（W4 审计）
        if (_wb.Document.Find(res.CloudA!) is not { } mov || _wb.Document.Find(res.CloudB!) is not { } rf)
        {
            _wb.SetStatus("质心对齐：基准/被移动实体无效");
            return;
        }

        Vector3 LocalCenter(EntityView c)
        {
            int n = _wb.RevealedPoints(c.Id);
            double sx = 0, sy = 0, sz = 0;
            for (int i = 0; i < n; i++)
            {
                sx += c.Frame.Xyz[i * 3]; sy += c.Frame.Xyz[i * 3 + 1]; sz += c.Frame.Xyz[i * 3 + 2];
            }
            return new Vector3((float)(sx / n), (float)(sy / n), (float)(sz / n));
        }
        Vector3 ToWorld(EntityView c, Vector3 lp) => new(
            (float)(c.Transform[0] * lp.X + c.Transform[1] * lp.Y + c.Transform[2] * lp.Z + c.Transform[3]),
            (float)(c.Transform[4] * lp.X + c.Transform[5] * lp.Y + c.Transform[6] * lp.Z + c.Transform[7]),
            (float)(c.Transform[8] * lp.X + c.Transform[9] * lp.Y + c.Transform[10] * lp.Z + c.Transform[11]));

        var movCenter = ToWorld(mov, LocalCenter(mov));
        var refCenter = ToWorld(rf, LocalCenter(rf));
        var d = refCenter - movCenter;
        var nx = (double[])mov.Transform.Clone();
        nx[3] += d.X;
        nx[7] += d.Y;
        nx[11] += d.Z;
        _wb.Document.Apply(new TransformEntityCmd(mov.Id, nx, $"质心对齐「{mov.Id}」"), recordHistory: false);
        _wb.RequestDraw();
        _wb.SetStatus($"质心对齐完成：「{mov.Id}」平移 ({d.X:F3}, {d.Y:F3}, {d.Z:F3}) 与「{rf.Id}」质心重合");
    }

    // ==================== 工具：随机采样 / 去噪 / 合并 / 导入 / 导出 ====================

    /// <summary>随机下采样：按比例均匀随机保留点（新实体；本地处理，不调 DLL）。</summary>
    internal async void RandomSampleTool()
    {
        var src = _wb.WorkingEntity;
        if (src is null) { _wb.SetStatus("此工具需要先有加载完成的点云实体"); return; }
        var op = new CloudToolOps.ToolOp
        {
            Id = "tool.random", Name = $"随机下采样 · {src.Id}",
            Description = "均匀随机保留一部分点为新实体（本地处理，不调 DLL）。建议值：预览 0.1、去噪前 0.3",
            DllPath = "", Entry = "",
            Params = new[]
            {
                new CloudToolOps.ToolParam { Name = "ratio", Label = "保留比例(0~1)", Type = "number", Default = "0.3", Min = 0.001, Max = 1 },
            },
        };
        var win = _wb.HostWindow;
        ToolParamResult? res;
        try { res = await ToolParamDialog.ShowAsync(win, op); }
        catch (Exception ex) { _wb.SetStatus($"工具对话框打开失败：{ex.Message}"); return; }
        if (res is null) return;   // 豁免：取消=用户意图，无需反馈（W4 审计）
        double ratio = Convert.ToDouble(res.Values[0], CultureInfo.InvariantCulture);
        try
        {
            var payload = new CloudPayload { Id = src.Id, Count = _wb.RevealedPoints(src.Id), Points = src.Frame.Xyz, ColorsRgb = src.Frame.ColorRgb, Source = src.Source };
            var (outs, _) = await Task.Run(() =>
            {
                var sampled = CloudPointIO.RandomSample(payload, ratio);
                return (new[] { sampled }, (string?)null);
            });
            var id = $"随机采样#{_toolSeq++}";
            AddToolEntity(id, outs[0], src);
            _wb.SetStatus($"随机下采样完成：{_wb.RevealedPoints(src.Id):N0} → {outs[0].Count:N0} 点（{id}）");
            _wb.RequestDraw();
        }
        catch (Exception ex) { _wb.SetStatus($"随机下采样失败：{ex.Message}"); }
    }

    /// <summary>离群点滤波：半径邻域计数不足的点剔除（新实体=内点；默认半径=包围盒对角 0.5% 自适应）。</summary>
    internal async void OutlierTool()
    {
        var src = _wb.WorkingEntity;
        if (src is null) { _wb.SetStatus("此工具需要先有加载完成的点云实体"); return; }
        int loaded = _wb.RevealedPoints(src.Id);
        if (loaded > 20_000_000)
        {
            _wb.SetStatus($"离群点滤波邻域查询成本高——当前 {loaded:N0} 点太大，请先 🎲 抽稀（建议 ≤2000 万）");
            return;
        }
        // 默认半径 = 包围盒对角线的 0.5%（自适应尺度）
        var diag = src.Frame.Bounds.Diagonal.Length;
        double defRadius = Math.Max(1e-4, diag * 0.005);
        var op = new CloudToolOps.ToolOp
        {
            Id = "tool.sor", Name = $"离群点滤波 · {src.Id}",
            Description = "半径邻域计数滤波（SOR 的格网加速等价实现）：半径内邻居 < 阈值的孤立点剔除，输出内点为新实体。半径默认=包围盒对角 0.5%；大数据先抽稀再滤波",
            DllPath = "", Entry = "",
            Params = new[]
            {
                new CloudToolOps.ToolParam { Name = "radius", Label = "邻域半径", Type = "number", Default = defRadius.ToString("F4", CultureInfo.InvariantCulture), Min = 1e-6 },
                new CloudToolOps.ToolParam { Name = "min_neighbors", Label = "最少邻居数", Type = "int", Default = "5", Min = 1, Max = 500 },
            },
        };
        var win = _wb.HostWindow;
        ToolParamResult? res;
        try { res = await ToolParamDialog.ShowAsync(win, op); }
        catch (Exception ex) { _wb.SetStatus($"工具对话框打开失败：{ex.Message}"); return; }
        if (res is null) return;   // 豁免：取消=用户意图，无需反馈（W4 审计）
        double radius = Convert.ToDouble(res.Values[0], CultureInfo.InvariantCulture);
        int minN = Convert.ToInt32(res.Values[1], CultureInfo.InvariantCulture);
        try
        {
            var payload = new CloudPayload { Id = src.Id, Count = loaded, Points = src.Frame.Xyz, ColorsRgb = src.Frame.ColorRgb, Source = src.Source };
            _wb.SetStatus($"离群点滤波执行中…（{loaded:N0} 点）");
            var (outs, _) = await Task.Run(() =>
            {
                var (kept, removed) = CloudPointIO.StatisticOutlierRemove(payload, radius, minN);
                return (new[] { kept }, removed);
            });
            var id = $"去噪#{_toolSeq++}";
            AddToolEntity(id, outs[0], src);
            _wb.SetStatus($"离群点滤波完成：剔除 {((long)loaded - outs[0].Count):N0} 个离群点，保留 {outs[0].Count:N0} 点（{id}）");
            _wb.RequestDraw();
        }
        catch (Exception ex) { _wb.SetStatus($"离群点滤波失败：{ex.Message}"); }
    }

    /// <summary>合并实体：全部可见已加载实体按世界坐标合并为一个新实体（合并结果取景，变换=单位阵）。</summary>
    internal void MergeTool()
    {
        var sources = _wb.Document.Entities.Where(c => _wb.IsEntityVisible(c.Id) && _wb.RevealedPoints(c.Id) > 0)
                                    .OrderBy(c => c.Id, StringComparer.OrdinalIgnoreCase)
                                    .ToList();
        if (sources.Count < 2)
        {
            _wb.SetStatus("合并需要至少两个可见的已加载实体（隐藏不需要的实体即可参与选择）");
            return;
        }
        try
        {
            // 世界坐标合并：各实体点先过自身变换（渲染即所见）
            var parts = new List<CloudPayload>();
            foreach (var c in sources)
            {
                int loaded = _wb.RevealedPoints(c.Id);
                var xf = c.Transform;
                var srcPts = c.Frame.Xyz;
                var pts = new float[loaded * 3];
                for (int i = 0; i < loaded; i++)
                {
                    pts[i * 3] = (float)(xf[0] * srcPts[i * 3] + xf[1] * srcPts[i * 3 + 1] + xf[2] * srcPts[i * 3 + 2] + xf[3]);
                    pts[i * 3 + 1] = (float)(xf[4] * srcPts[i * 3] + xf[5] * srcPts[i * 3 + 1] + xf[6] * srcPts[i * 3 + 2] + xf[7]);
                    pts[i * 3 + 2] = (float)(xf[8] * srcPts[i * 3] + xf[9] * srcPts[i * 3 + 1] + xf[10] * srcPts[i * 3 + 2] + xf[11]);
                }
                parts.Add(new CloudPayload { Id = c.Id, Count = loaded, Points = pts, ColorsRgb = c.Frame.ColorRgb });
            }
            var merged = CloudPointIO.Merge(parts);
            var id = $"合并#{_toolSeq++}";
            _wb.SetCloud(merged.Count, merged.Points, merged.ColorsRgb, "工具", id, keepCamera: false);
            _wb.SetStatus($"合并完成：{string.Join(" + ", sources.Select(s => $"{s.Id}({_wb.RevealedPoints(s.Id):N0})"))} → {id}（{merged.Count:N0} 点）");
            _wb.RequestDraw();
        }
        catch (Exception ex) { _wb.SetStatus($"合并失败：{ex.Message}"); }
    }

    /// <summary>导入点云：PLY（ascii/binary）/ LAS 走 CloudPointIO；XYZ/CSV 文本（.xyz/.txt/.csv/.pts）
    /// 走 Domain XyzReader（D2 导入切换，帧+跳行计数）→ 新实体（新数据源取景）。</summary>
    internal async void ImportTool()
    {
        var top = _wb.HostWindow;
        if (top is null) return;
        var files = await top.StorageProvider.OpenFilePickerAsync(new Avalonia.Platform.Storage.FilePickerOpenOptions
        {
            Title = "导入点云（PLY / XYZ / CSV）",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new Avalonia.Platform.Storage.FilePickerFileType("点云文件") { Patterns = new[] { "*.ply", "*.las", "*.xyz", "*.csv", "*.txt", "*.pts" } },
            },
        });
        var file = files.FirstOrDefault();
        if (file is null) return;
        var path = file.Path.LocalPath;
        _wb.SetStatus($"导入中…{System.IO.Path.GetFileName(path)}");
        try
        {
            // D2 导入切换（派工条款 3）：文本分支按现版 LoadFrom fallthrough 路由——.xyz/.txt/.csv/.pts
            // （及未知文本扩展名）全走 Domain XyzReader（帧 + 坏行跳行计数）；PLY/LAS 仍走 CloudPointIO 不动
            var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
            int count;
            float[] points;
            byte[]? colorsRgb;
            int skipped = 0;
            if (ext is ".ply" or ".las")
            {
                var payload = await Task.Run(() => CloudPointIO.LoadFrom(path));
                if (payload.Count <= 0) throw new Exception("文件不含有效点");
                count = payload.Count;
                points = payload.Points;
                colorsRgb = payload.ColorsRgb;
                var id = string.IsNullOrWhiteSpace(payload.Id) ? $"导入#{_toolSeq++}" : payload.Id;
                _wb.SetCloud(count, points, colorsRgb, "导入", id, keepCamera: false);   // 非命令路径（导入不入撤销，现行为）
                _wb.SetStatus($"导入完成：{System.IO.Path.GetFileName(path)} → {id}（{count:N0} 点" +
                                (colorsRgb is null ? "，无颜色" : "，含 RGB") + "）");
                return;
            }

            // XYZ/CSV 文本：XyzReader.Read → 帧数组直建（Pts=frame.Xyz / Col=frame.ColorRgb 共享引用，
            // 载荷不可变约定下零拷贝入账本，派工条款 2②）；坏行已跳过并计数（现版语义）
            var read = await Task.Run(() => XyzReader.Read(path));
            count = read.Frame.Count;
            points = read.Frame.Xyz;
            colorsRgb = read.Frame.ColorRgb;
            skipped = read.SkippedLines;
            var xyzId = System.IO.Path.GetFileNameWithoutExtension(path);   // 对齐现版 LoadXyz payload.Id 语义
            if (string.IsNullOrWhiteSpace(xyzId)) xyzId = $"导入#{_toolSeq++}";
            _wb.SetCloud(count, points, colorsRgb, "导入", xyzId, keepCamera: false);
            _wb.SetStatus($"导入完成：{System.IO.Path.GetFileName(path)} → {xyzId}（{count:N0} 点" +
                            (skipped > 0 ? $"，跳过 {skipped:N0} 行" : "") +
                            (colorsRgb is null ? "，无颜色" : "，含 RGB") + "）");
        }
        catch (Exception ex)
        {
            _wb.SetStatus($"导入失败：{ex.Message}");
        }
    }

    /// <summary>导出点云：当前工作实体保存为 PLY（含 RGB 与法线）/ LAS / XYZ 文件。</summary>
    internal async void ExportTool()
    {
        var src = _wb.WorkingEntity;
        if (src is null) { _wb.SetStatus("此工具需要先有加载完成的点云实体"); return; }
        var top = _wb.HostWindow;
        if (top is null) return;
        var file = await top.StorageProvider.SaveFilePickerAsync(new Avalonia.Platform.Storage.FilePickerSaveOptions
        {
            Title = "导出点云（PLY 含 RGB / XYZ 文本）",
            SuggestedFileName = src.Id,
            DefaultExtension = "ply",
            FileTypeChoices = new[]
            {
                new Avalonia.Platform.Storage.FilePickerFileType("PLY（ascii，含颜色与法线）") { Patterns = new[] { "*.ply" } },
                new Avalonia.Platform.Storage.FilePickerFileType("LAS 1.2") { Patterns = new[] { "*.las" } },
                new Avalonia.Platform.Storage.FilePickerFileType("XYZ 文本") { Patterns = new[] { "*.xyz" } },
            },
        });
        if (file is null) return;
        var path = file.Path.LocalPath;
        _wb.SetStatus($"导出中…{System.IO.Path.GetFileName(path)}");
        try
        {
            var payload = new CloudPayload { Id = src.Id, Count = _wb.RevealedPoints(src.Id), Points = src.Frame.Xyz, ColorsRgb = src.Frame.ColorRgb, Source = src.Source };
            float[]? nrm = _wb.TryGetEntityNormals(src.Id, out var n) && n is not null && n.Length >= payload.Count * 3 ? n : null;
            await Task.Run(() => CloudPointIO.SaveTo(path, payload, nrm));
            _wb.SetStatus($"导出完成：{src.Id}({_wb.RevealedPoints(src.Id):N0} 点{(nrm is not null ? "，含法线" : "")}) → {path}");
        }
        catch (Exception ex)
        {
            _wb.SetStatus($"导出失败：{ex.Message}");
        }
    }

    /// <summary>体素抽稀工具：确定性每体素取首点（本地处理，与算子库质心版语义互补）。</summary>
    internal async void VoxelSampleTool()
    {
        var src = _wb.WorkingEntity;
        if (src is null) { _wb.SetStatus("此工具需要先有加载完成的点云实体"); return; }
        var diag = src.Frame.Bounds.Diagonal.Length;
        var op = new CloudToolOps.ToolOp
        {
            Id = "tool.voxel", Name = $"体素抽稀 · {src.Id}",
            Description = "确定性体素下采样：每体素取首点（同输入同输出）。体素尺寸默认=包围盒对角/256；与 ⚙「体素下采样」算子（取质心）语义不同",
            DllPath = "", Entry = "",
            Params = new[]
            {
                new CloudToolOps.ToolParam { Name = "voxel", Label = "体素尺寸", Type = "number", Default = Math.Max(0.001, diag / 256).ToString("F4", CultureInfo.InvariantCulture), Min = 1e-6 },
            },
        };
        var win = _wb.HostWindow;
        ToolParamResult? res;
        try { res = await ToolParamDialog.ShowAsync(win, op); }
        catch (Exception ex) { _wb.SetStatus($"工具对话框打开失败：{ex.Message}"); return; }
        if (res is null) return;   // 豁免：取消=用户意图，无需反馈（W4 审计）
        double voxel = Convert.ToDouble(res.Values[0], CultureInfo.InvariantCulture);
        try
        {
            var payload = new CloudPayload { Id = src.Id, Count = _wb.RevealedPoints(src.Id), Points = src.Frame.Xyz, ColorsRgb = src.Frame.ColorRgb, Source = src.Source };
            _wb.SetStatus($"体素抽稀执行中…（{_wb.RevealedPoints(src.Id):N0} 点）");
            var (kept, count) = await Task.Run(() => CloudPointIO.VoxelDownsample(payload, voxel));
            var id = $"体素#{_toolSeq++}";
            AddToolEntity(id, kept, src);
            _wb.SetStatus($"体素抽稀完成：{_wb.RevealedPoints(src.Id):N0} → {count:N0} 点（{id}）");
            _wb.RequestDraw();
        }
        catch (Exception ex) { _wb.SetStatus($"体素抽稀失败：{ex.Message}"); }
    }

    // ==================== 算子直调（工具菜单项 → 对话框 → NativeAlgo） ====================

    /// <summary>执行工具算子：单输入 = 有选区者优先（重发全量点），否则第一个可见实体；
    /// 双输入（对比/配准）= 对话框选基准/被测（预选：有选区者与其余首个可见实体）。
    /// 对话框取消/执行失败仅提示；输出点云逐个成新实体，成功消息进状态栏。</summary>
    internal async void RunToolOp(CloudToolOps.ToolOp op)
    {
        var sel = _wb.Document.Entities.FirstOrDefault(c => (c.Selection?.Count ?? 0) > 0 && _wb.RevealedPoints(c.Id) > 0);
        var visible = _wb.Document.Entities.Where(c => _wb.IsEntityVisible(c.Id) && _wb.RevealedPoints(c.Id) > 0).ToList();
        var src = sel ?? visible.FirstOrDefault() ?? _wb.Document.Entities.FirstOrDefault(c => _wb.RevealedPoints(c.Id) > 0);
        if (src is null)
        {
            _wb.SetStatus($"「{op.Name}」需要先有加载完成的点云实体");
            return;
        }

        // 双实体候选（加载完成的可见实体，选区优先排序）
        List<string>? choices = op.CloudInputs == 2
            ? visible.Select(c => c.Id).ToList()
            : null;
        if (choices is not null && choices.Count < 2)
        {
            _wb.SetStatus($"「{op.Name}」需要两个可见的已加载点云实体（基准/被测）——当前只有 {choices.Count} 个");
            return;
        }
        if (choices is not null && sel is not null)
        {
            choices.Remove(src.Id);
            choices.Insert(0, src.Id);
        }

        var prefill = BuildRoiPrefill(op, src);
        var win = _wb.HostWindow;
        ToolParamResult? res;
        try { res = await ToolParamDialog.ShowAsync(win, op, prefill, choices, (sel?.Id, null)); }
        catch (Exception ex) { _wb.SetStatus($"工具对话框打开失败：{ex.Message}"); return; }
        if (res is null) return;   // 豁免：取消=用户意图，无需反馈（W4 审计）

        var inputs = new List<CloudPayload>();
        if (op.CloudInputs == 2 && choices is not null)
        {
            foreach (var cid in new[] { res.CloudA, res.CloudB })
            {
                if (cid is null || _wb.Document.Find(cid) is not { } c || _wb.RevealedPoints(c.Id) <= 0)
                {
                    _wb.SetStatus($"「{op.Name}」基准/被测实体无效");
                    return;
                }
                inputs.Add(new CloudPayload { Id = c.Id, Count = _wb.RevealedPoints(c.Id), Points = c.Frame.Xyz, ColorsRgb = c.Frame.ColorRgb, Source = c.Source });
            }
        }
        else
        {
            inputs.Add(new CloudPayload { Id = src.Id, Count = _wb.RevealedPoints(src.Id), Points = src.Frame.Xyz, ColorsRgb = src.Frame.ColorRgb, Source = src.Source });
        }

        _wb.SetStatus($"「{op.Name}」执行中…（{string.Join(" vs ", inputs.Select(i => i.Id))}）");
        try
        {
            var (outs, msg) = await Task.Run(() => _tools.Invoke(op, inputs, res.Values));
            var created = new List<string>();
            foreach (var oc in outs)
            {
                if (oc.Count <= 0 || oc.Points.Length < oc.Count * 3) continue;
                var id = $"{op.Name}#{_toolSeq++}";
                _wb.SetCloud(oc.Count, oc.Points, oc.ColorsRgb, "工具", id, keepCamera: false);
                created.Add($"{id}({oc.Count:N0})");
            }
            _wb.SetStatus($"「{op.Name}」完成：{created.Count} 个输出" + (created.Count > 0 ? $" {string.Join("、", created)}" : "")
                            + (msg is null ? "" : $" | {msg}"));
        }
        catch (Exception ex)
        {
            _wb.SetStatus($"「{op.Name}」失败：{ex.Message}");
        }
    }

    /// <summary>工具参数预填：①ROI 类（x/y/w/h、roi_*）= 最近框选的世界包围盒；②剖面类（x0/y0/x1/y1）=
    /// 最后一条量测线两端点的世界坐标。无可用来源返回 null（对话框用声明默认值）。</summary>
    private Dictionary<string, string>? BuildRoiPrefill(CloudToolOps.ToolOp op, EntityView src)
    {
        var map = new Dictionary<string, string>();
        if (_wb.LastSelectionBounds is { } r)
        {
            void Fill(string n, string? v)
            {
                if (v is not null && op.Params.Any(p => p.Name == n)) map[n] = v;
            }
            Fill("x", r.x.ToString("F3", CultureInfo.InvariantCulture));
            Fill("roi_x", r.x.ToString("F3", CultureInfo.InvariantCulture));
            Fill("y", r.y.ToString("F3", CultureInfo.InvariantCulture));
            Fill("roi_y", r.y.ToString("F3", CultureInfo.InvariantCulture));
            Fill("w", r.w.ToString("F3", CultureInfo.InvariantCulture));
            Fill("roi_w", r.w.ToString("F3", CultureInfo.InvariantCulture));
            Fill("width", r.w.ToString("F3", CultureInfo.InvariantCulture));
            Fill("h", r.h.ToString("F3", CultureInfo.InvariantCulture));
            Fill("roi_h", r.h.ToString("F3", CultureInfo.InvariantCulture));
            Fill("height", r.h.ToString("F3", CultureInfo.InvariantCulture));
            Fill("z_low", r.z.ToString("F3", CultureInfo.InvariantCulture));
            Fill("z_high", (r.z + 0.1).ToString("F3", CultureInfo.InvariantCulture));
        }
        if (_wb.LastMeasureEndpoints is { } lastRef && op.Params.Any(p => p.Name is "x0" or "x1"))
        {
            var pa = _wb.WorldOf(lastRef.First.Cloud, lastRef.First.Index);
            var pb = _wb.WorldOf(lastRef.Last.Cloud, lastRef.Last.Index);
            if (pa is { } a && pb is { } b)
            {
                map["x0"] = a.X.ToString("F3", CultureInfo.InvariantCulture);
                map["y0"] = a.Y.ToString("F3", CultureInfo.InvariantCulture);
                map["x1"] = b.X.ToString("F3", CultureInfo.InvariantCulture);
                map["y1"] = b.Y.ToString("F3", CultureInfo.InvariantCulture);
            }
        }
        return map.Count > 0 ? map : null;
    }

    // ==================== 生命周期 ====================

    /// <summary>释放算子工具原生句柄（View.Dispose 调用，原 _tools.Dispose 锚点）。</summary>
    public void Dispose()
    {
        _tools.Dispose();
    }
}
