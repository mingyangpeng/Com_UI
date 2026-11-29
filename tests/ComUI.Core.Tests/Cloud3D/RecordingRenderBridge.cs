using System.Collections.Generic;
using System.Linq;
using ComUI.Plugin.Cloud3D.Workbench;

namespace ComUI.Core.Tests;

/// <summary>
/// 调用序列记录 fake IRenderBridge（D3b 测试基建，跨测试文件共享）：五操作按调用顺序记录
/// 操作名/Id/参数——渲染映射表（DocumentRenderMapper）单测据此做"顺序+参数"调用序列断言
/// （非仅调用与否）。不触 GlCloudRenderer/Avalonia 顶层。
/// </summary>
internal sealed class RecordingRenderBridge : IRenderBridge
{
    /// <summary>单次桥调用记录：Op ∈ {UploadFrame, RemoveVisual, ApplyTransform, ApplyStyle, ApplySelection}，
    /// 其余槽位按操作类型填充（未用槽位=null）。</summary>
    public sealed record BridgeCall(string Op, string Id, EntityView? Entity, double[]? Matrix, DisplayStyle? Style, SelectionMask? Mask);

    /// <summary>按调用顺序累计的调用日志。</summary>
    public List<BridgeCall> Log { get; } = new();

    /// <summary>操作名序列（顺序断言用）。</summary>
    public IEnumerable<string> Ops => Log.Select(c => c.Op);

    public void UploadFrame(EntityView e) => Log.Add(new BridgeCall("UploadFrame", e.Id, e, null, null, null));

    public void RemoveVisual(string id) => Log.Add(new BridgeCall("RemoveVisual", id, null, null, null, null));

    public void ApplyTransform(string id, double[] m) => Log.Add(new BridgeCall("ApplyTransform", id, null, m, null, null));

    public void ApplyStyle(string id, DisplayStyle s) => Log.Add(new BridgeCall("ApplyStyle", id, null, null, s, null));

    public void ApplySelection(string id, SelectionMask m) => Log.Add(new BridgeCall("ApplySelection", id, null, null, null, m));
}
