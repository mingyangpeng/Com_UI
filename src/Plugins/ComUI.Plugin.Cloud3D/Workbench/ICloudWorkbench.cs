namespace ComUI.Plugin.Cloud3D.Workbench;

/// <summary>
/// 渲染桥（蓝图 §3.4 v2.1 渲染面收窄）：Controller/ToolRunner 永不接触 GlCloudRenderer 具体类，
/// 只经本接口的五个操作触达渲染——fake 可单测（G3）。操作与 DocumentChange 一一对应（刷新责任映射表）：
/// FrameReplaced/Added→<see cref="UploadFrame"/>、Removed→<see cref="RemoveVisual"/>、
/// Transformed→<see cref="ApplyTransform"/>、StyleChanged→<see cref="ApplyStyle"/>、
/// SelectionChanged→<see cref="ApplySelection"/>。
/// </summary>
public interface IRenderBridge
{
    /// <summary>整帧上传（FrameReplaced/Added）：实体壳+点/色/法线缓冲+样式+变换。
    /// D3b：实现段含整帧视觉重建尾段——光照恢复（法线存在性驱动）与选区遮罩还原（选区非空时）。</summary>
    void UploadFrame(EntityView e);

    /// <summary>移除实体视觉（Removed）。</summary>
    void RemoveVisual(string id);

    /// <summary>应用视图级 4×4 变换（行主序 16 元素）（Transformed）。</summary>
    void ApplyTransform(string id, double[] m);

    /// <summary>应用显示风格（StyleChanged）。</summary>
    void ApplyStyle(string id, DisplayStyle s);

    /// <summary>应用选区遮罩（SelectionChanged）。</summary>
    void ApplySelection(string id, SelectionMask m);
}

/// <summary>
/// 3D 工作台契约（蓝图 §3.4 定型，G3 判定物）：4 个 Controller（Keyboard/Toolbar/ParamsPanel/ToolRunner）
/// 只依赖本接口。组合根=Cloud3DView（实现段见 Cloud3DView.Workbench.cs）。
/// </summary>
/// <remarks>
/// D2 接管（2026-11-22）：蓝图 §3.4 的 <c>WorkbenchDocument Document { get; }</c> 成员本批落地
/// （B4 留的豁免位补上）；成员集到此<b>定型</b>（蓝图 §3.4 全量：Document/Render/SetStatus/
/// RequestDraw/WorkingEntity/WorkbenchRefresh）。
/// D3a 命令接线（2026-11-22）：Remove/Transform/Add/Extract 四路生产操作改 Document.Apply。
/// D3c 单账本化（2026-11-23）：实体账本唯一来源=Document.Entities（View 过渡账本随镜像桥退役），
/// 刷新唯一供能=Document.Changed 事件链；过渡期读写 View 拥有状态仍经
/// <see cref="ICloudWorkbenchView"/>（同程序集 internal，已收缩至渲染/相机/覆盖层域）。
/// </remarks>
public interface ICloudWorkbench
{
    /// <summary>工作台文档：实体有序集（顺序=树序，唯一实体账本）+ 命令历史。</summary>
    WorkbenchDocument Document { get; }

    /// <summary>渲染操作子集（五操作，见 <see cref="IRenderBridge"/>）。</summary>
    IRenderBridge Render { get; }

    /// <summary>状态栏反馈（树/工具/面板共用通道）。</summary>
    void SetStatus(string message);

    /// <summary>请求重绘（渲染调度单点）。</summary>
    void RequestDraw();

    /// <summary>工作实体（树联动优先）。D3c 单账本：PickWorkingEntity 直接返回文档实体。</summary>
    EntityView? WorkingEntity { get; }

    /// <summary>唯一刷新事件（蓝图 §3.4 ★）：阶段 3（D3c）起经 Document.Changed 广播供能
    /// （CloudsChanged 别名实现，消费方零改动）。</summary>
    event Action? WorkbenchRefresh;
}
