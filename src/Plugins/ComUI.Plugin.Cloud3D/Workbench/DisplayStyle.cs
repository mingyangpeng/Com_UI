using OpenTK.Mathematics;

namespace ComUI.Plugin.Cloud3D.Workbench;

/// <summary>
/// 实体显示风格（可变，随 StyleChanged 变更通知）。默认值对齐现渲染器实体初始态
/// （ColorMode=1 / PointSize=3 / 单色 (0.7,0.75,0.8) / 可见）。
/// </summary>
public sealed class DisplayStyle
{
    /// <summary>着色模式（0=单色，1=RGB，与现 GlCloudRenderer 实体契约一致）。</summary>
    public int ColorMode { get; set; } = 1;

    /// <summary>点大小（像素）。</summary>
    public float PointSize { get; set; } = 3f;

    /// <summary>单色模式下的颜色。</summary>
    public Vector3 SingleColor { get; set; } = new(0.7f, 0.75f, 0.8f);

    /// <summary>是否可见。</summary>
    public bool Visible { get; set; } = true;

    /// <summary>锁定（不可删除/改名，切数据源保留）——与渲染无关：语义归账本（文档实体）与树面板。</summary>
    public bool Locked { get; set; }
}
