namespace ComUI.Domain.Points;

/// <summary>
/// Domain 本地双精度锚点（v2.1 排雷）：PointFrame.Origin 等公共表面禁用 OpenTK 类型——
/// 插件目录自带一份 OpenTK（自包含部署），插件 ALC 消费 Domain 公共表面上的 OpenTK 类型
/// 时两侧是不同程序集的两个类型身份（运行时 MissingMethodException 级，单 ALC 单测测不出）。
/// 域内部计算可随意用 OpenTK（不越公共表面即可，蓝图 §2 规则 5 + PM 预审 2026-11-22）。
/// </summary>
public readonly record struct Origin3(double X, double Y, double Z)
{
    /// <summary>零锚点（纯局部坐标数据）。</summary>
    public static Origin3 Zero { get; } = new(0, 0, 0);
}
