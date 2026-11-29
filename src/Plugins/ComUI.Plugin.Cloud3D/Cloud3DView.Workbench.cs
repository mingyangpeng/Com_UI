using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using ComUI.Sdk;
using ComUI.Plugin.Cloud3D.Workbench;
using OpenTK.Mathematics;

namespace ComUI.Plugin.Cloud3D;

/// <summary>
/// Cloud3DView 的 ICloudWorkbench 实现段（B4 第三刀，分部文件）：组合根按蓝图 §3.4 实现工作台契约。
/// 渲染面收窄：IRenderBridge 五操作映射 GlCloudRenderer（Controller/ToolRunner 永不接触渲染器具体类）；
/// SetStatus/RequestDraw 由既有机制供能；WorkbenchRefresh=CloudsChanged 的契约别名（蓝图 §3.4 注：
/// 阶段 3 切 Document.Changed 供能——D3c 落地：CloudsChanged 由 OnDocumentChanged 对拓扑/几何/变换类
/// 变更统一广播 + 显隐/锁定/改名/上传完成原位点触发，消费方零改动）。
/// D2 接管：Document 成员落地（现居 Cloud3DView.cs 主文件——D3c 镜像桥分部文件已退役）。
/// D3a 命令接线：Remove/Transform/Add/Extract 四路生产操作改 Document.Apply。
/// D3b 渲染路径切换：命令路径渲染唯一链=命令 Do→Changed→DocumentRenderMapper→IRenderBridge。
/// D3c 单账本化（2026-11-23）：实体账本=Document.Entities 单一来源（View 内部账本类型随镜像桥退役）；
/// 非命令路径渲染/树跟随全数经 Changed 事件链（Notify 直改 + 映射表分派），渲染器直调余量清零；
/// ICloudWorkbenchView 过渡面收缩（实体读写成员删除——消费方改走 Document/RevealedPoints）。
/// </summary>
public sealed partial class Cloud3DView
{
    // ==================== IRenderBridge（渲染面收窄：五操作 → GlCloudRenderer 映射，蓝图 §3.4） ====================

    /// <summary>渲染映射表（D3b）：Document.Changed → 桥操作分派（构造接线于 Cloud3DView ctor）。</summary>
    private DocumentRenderMapper RenderMapper = null!;

    /// <summary>整帧上传（FrameReplaced/Added）：实体壳+点/色/法线缓冲，随后样式与变换（首帧发布顺序契约）。
    /// D3b：整帧视觉重建尾段收编——光照恢复（法线存在性驱动）与选区遮罩还原（§3.5"引用不重建 ⇒
    /// 选中状态不丢"的撤销恢复语义）。D3c：重发保留既有法线——法线=渲染域派生数据（原账本字段直读
    /// 改为自渲染器读回；长度兼容才保留，与原 SetCloud 更新语义一致）。</summary>
    void IRenderBridge.UploadFrame(EntityView e)
    {
        var f = e.Frame;
        _renderer.TryGetNormals(e.Id, out var nrm);
        if (nrm is null || nrm.Length < f.Count * 3) nrm = f.Normals;
        _renderer.BeginUpload(e.Id, f.Count, f.Bounds.Min, f.Bounds.Max, f.Xyz, f.ColorRgb, nrm);
        _renderer.SetEntityStyle(e.Id, e.Style.ColorMode, e.Style.PointSize, e.Style.SingleColor);
        _renderer.SetEntityTransform(e.Id, e.Transform);
        _renderer.SetEntityLit(e.Id, nrm is not null);   // 法线保留则恢复光照（同 SetCloud 更新语义）
        if (e.Selection is { } m) ((IRenderBridge)this).ApplySelection(e.Id, m);   // 选区视觉还原（§3.5 同引用重插语义）
    }

    void IRenderBridge.RemoveVisual(string id) => _renderer.RemoveEntity(id);

    void IRenderBridge.ApplyTransform(string id, double[] m) => _renderer.SetEntityTransform(id, m);

    void IRenderBridge.ApplyStyle(string id, DisplayStyle s)
    {
        _renderer.SetEntityStyle(id, s.ColorMode, s.PointSize, s.SingleColor);
        _renderer.SetVisible(id, s.Visible);
    }

    /// <summary>选区遮罩 → 渲染器 0/255 掩码（255=选中，与框选写入语义一致）。点数取自文档实体帧。</summary>
    void IRenderBridge.ApplySelection(string id, SelectionMask m)
    {
        if (Document.Find(id) is not { } e) return;
        var mask = new byte[e.Frame.Count];
        foreach (var i in m.SelectedIndices())
            if ((uint)i < (uint)e.Frame.Count) mask[i] = 255;
        _renderer.SetSelection(id, mask);
    }

    // ==================== ICloudWorkbench（蓝图 §3.4 定型成员） ====================

    /// <summary>工作台文档（D2 接管，D3c 单账本）：实体集=唯一实体账本。</summary>
    WorkbenchDocument ICloudWorkbench.Document => Document;

    IRenderBridge ICloudWorkbench.Render => this;

    void ICloudWorkbench.SetStatus(string message) => _ctx?.SetStatus(message);

    void ICloudWorkbench.RequestDraw() => Draw();

    /// <summary>工作实体（树联动优先）。D3c 单账本：PickWorkingEntity 直接返回文档实体。</summary>
    EntityView? ICloudWorkbench.WorkingEntity => PickWorkingEntity();

    /// <summary>唯一刷新事件（蓝图 §3.4）：由 CloudsChanged 供能——D3c 后 CloudsChanged 自 Document.Changed
    /// 广播（拓扑/几何/变换）+ 显隐/锁定/改名/上传完成原位点，消费方零改动。</summary>
    event Action? ICloudWorkbench.WorkbenchRefresh
    {
        add => CloudsChanged += value;
        remove => CloudsChanged -= value;
    }

    // ==================== ICloudWorkbenchView（过渡期视图面：Controller/ToolRunner 收敛入口） ====================

    void ICloudWorkbenchView.SetCloud(int count, float[] points, byte[]? colorsRgb, string? source, string? id, bool keepCamera)
        => SetCloud(count, points, colorsRgb, source, id, keepCamera);

    int ICloudWorkbenchView.EffStride => EffStride;

    void ICloudWorkbenchView.ClearSelection() => ClearSelection();

    /// <summary>实体已揭示（渐进上传已可见）点数：上传游标读数（D3c 新增——原账本 Loaded 字段读数
    /// 收编为渲染管线状态查询；无游标=全量）。工具输入载荷/守卫按揭示进度截取（现行为）。</summary>
    int ICloudWorkbenchView.RevealedPoints(string id) => Document.Find(id) is { } e ? LoadedOf(e) : 0;

    bool ICloudWorkbenchView.IsEntityVisible(string id) => _renderer.IsVisible(id);

    void ICloudWorkbenchView.SetEntityNormals(string id, float[] normals) => _renderer.SetNormals(id, normals);

    void ICloudWorkbenchView.SetEntityLit(string id, bool lit) => _renderer.SetEntityLit(id, lit);

    bool ICloudWorkbenchView.TryGetEntityNormals(string id, out float[]? normals) => _renderer.TryGetNormals(id, out normals);

    // （D3a：ICloudWorkbenchView.PushUndo 已随 CloudUndo 快照栈退役；D3c：实体读写五成员随单账本化退役
    //  ——消费方改走 Document.Entities/Document.Find/WorkingEntity/Changed 事件链）

    void ICloudWorkbenchView.ResetView() => ResetView();

    void ICloudWorkbenchView.ApplyPreset(int idx) => ApplyPreset(idx);

    void ICloudWorkbenchView.SetLockPitch(bool locked) => _lockPitch = locked;

    int ICloudWorkbenchView.Stride { get => _stride; set => _stride = value; }

    float ICloudWorkbenchView.FarClip { get => _farClip; set => _farClip = value; }

    int ICloudWorkbenchView.MeasureCount => _measurements.Count;

    double[][] ICloudWorkbenchView.MeasurePolylines() => MeasurePolylines();

    IReadOnlyList<(double X, double Y, double Z)> ICloudWorkbenchView.PickHistory => _pickHistory;

    (double x, double y, double z, double w, double h)? ICloudWorkbenchView.LastSelectionBounds => _lastSelBounds;

    ((string Cloud, int Index) First, (string Cloud, int Index) Last)? ICloudWorkbenchView.LastMeasureEndpoints
        => _measurements.Count == 0 ? null : (_measurements[^1].Points[0], _measurements[^1].Points[^1]);

    Vector3? ICloudWorkbenchView.WorldOf(string cloudId, int index) => WorldOf(cloudId, index);

    void ICloudWorkbenchView.SaveViewSettings() => SaveViewSettings();

    string ICloudWorkbenchView.SourceTopic => _sourceTopic;

    void ICloudWorkbenchView.SwitchSource(string topic) => SwitchSource(topic);

    void ICloudWorkbenchView.SetZClip(int axis, float? lo, float? hi) => _renderer.SetZClip(axis, lo, hi);

    void ICloudWorkbenchView.SetEntityColorRange(string id, float? lo, float? hi) => _renderer.SetEntityColorRange(id, lo, hi);

    void ICloudWorkbenchView.SetLightStrength(float strength) => _renderer.SetLightStrength(strength);

    Window? ICloudWorkbenchView.HostWindow => TopLevel.GetTopLevel(this) as Window;

    IBus ICloudWorkbenchView.Bus => _bus;
}
