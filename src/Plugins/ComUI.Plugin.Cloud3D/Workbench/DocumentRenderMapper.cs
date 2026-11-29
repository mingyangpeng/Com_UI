using System;

namespace ComUI.Plugin.Cloud3D.Workbench;

/// <summary>
/// D3b 渲染映射表（蓝图 §3.4 刷新责任映射）：WorkbenchDocument.Changed 粒度事件 → IRenderBridge
/// 五操作的一一分派。命令路径渲染唯一链 = 命令 Do（文档先行更新）→ Changed → 本表 → 桥操作
/// （桥实现段 Cloud3DView.Workbench.cs，映射 GlCloudRenderer）——命令路径上 View/Runner 对渲染器的
/// 直调随本表落地摘除（双写去重，D3b 批次核心）。
/// 映射表（7 种 Kind 一一对应）：FrameReplaced/Added→<see cref="IRenderBridge.UploadFrame"/>、
/// Removed→<see cref="IRenderBridge.RemoveVisual"/>、Transformed→<see cref="IRenderBridge.ApplyTransform"/>、
/// StyleChanged→<see cref="IRenderBridge.ApplyStyle"/>、SelectionChanged→<see cref="IRenderBridge.ApplySelection"/>、
/// Renamed→无渲染操作（渲染器无名字概念——树面板消费）。
/// 分派规则：Removed 按载荷直派（幂等——实体已不在文档，不回查）；其余 Kind 先回查文档实体取现态
/// （找不到=静默跳过：渲染只跟随文档实态）。SelectionChanged 的 Selection=null（全未选）→ 空遮罩
/// （渲染高亮清零）。D3c 单账本化：命令与非命令路径统一经本表分派（非命令直改经 Document.Notify
/// 发同一粒度事件）——渲染跟随唯一链，直调余量清零。
/// 独立类（不触 Avalonia/GlCloudRenderer 具体类）→ recording fake 桥可做调用序列单测（G3）。
/// 线程约定：仅 UI 线程（与 Document 一致，蓝图 §5）。
/// </summary>
public sealed class DocumentRenderMapper
{
    private readonly WorkbenchDocument _doc;
    private readonly IRenderBridge _bridge;

    /// <param name="doc">工作台文档（分派时回查实体现态）。</param>
    /// <param name="bridge">渲染桥（分派目标；组合根=Cloud3DView 自实现）。</param>
    public DocumentRenderMapper(WorkbenchDocument doc, IRenderBridge bridge)
    {
        _doc = doc ?? throw new ArgumentNullException(nameof(doc));
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
    }

    /// <summary>映射表分派（View 的 Changed 处理器在跟随步骤之后调用；独立公开=recording fake
    /// 序列断言测试入口）。</summary>
    public void Dispatch(DocumentChange ch)
    {
        switch (ch.Kind)
        {
            case ChangeKind.Added:
            case ChangeKind.FrameReplaced:
                if (_doc.Find(ch.EntityId) is { } ea) _bridge.UploadFrame(ea);
                break;
            case ChangeKind.Removed:
                _bridge.RemoveVisual(ch.EntityId);   // 幂等直派（实体已不在文档，无需回查）
                break;
            case ChangeKind.Transformed:
                if (_doc.Find(ch.EntityId) is { } et) _bridge.ApplyTransform(ch.EntityId, et.Transform);
                break;
            case ChangeKind.StyleChanged:
                if (_doc.Find(ch.EntityId) is { } es) _bridge.ApplyStyle(ch.EntityId, es.Style);
                break;
            case ChangeKind.SelectionChanged:
                if (_doc.Find(ch.EntityId) is { } el)
                    _bridge.ApplySelection(ch.EntityId, el.Selection ?? new SelectionMask());   // null=全未选 → 空遮罩
                break;
            case ChangeKind.Renamed:
                break;   // 渲染器无名字概念 → 无渲染操作（树面板消费）
        }
    }
}
