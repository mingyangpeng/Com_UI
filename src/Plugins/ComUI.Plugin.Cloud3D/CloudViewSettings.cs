using ComUI.Sdk;

namespace ComUI.Plugin.Cloud3D;

/// <summary>
/// 3D 工作台视图设置持久化（config/cloud3d_view.json）：抽稀/截断/切片/色带域/投影/锁定轴。
/// Load 容错（坏 JSON/缺字段回默认，容错实现在 CloudConfigStore）；变更即存由视图负责；
/// 写盘经 CloudConfigStore 原子写（temp+rename，2026-11-22 V4 迁入）。
/// </summary>
public sealed class CloudViewSettings
{
    public int Stride { get; set; } = 1;
    public double FarClip { get; set; }
    public int ClipAxis { get; set; } = 1;
    public double? ClipLo { get; set; }
    public double? ClipHi { get; set; }
    public double? ColorMin { get; set; }
    public double? ColorMax { get; set; }
    public int Projection { get; set; }
    public bool LockPitch { get; set; }

    public static CloudViewSettings Load(string path)
    {
        var def = new CloudViewSettings();
        var d = CloudConfigStore.Load<CloudViewSettings>(path);   // 缺文件/坏 JSON → null（容错语义在 Store）
        if (d is null) return def;
        // 容错钳制
        d.Stride = Math.Clamp(d.Stride, 1, 10000);
        d.ClipAxis = Math.Clamp(d.ClipAxis, 0, 2);
        d.Projection = Math.Clamp(d.Projection, 0, 1);
        if (d.ClipLo is not null && d.ClipHi is not null && d.ClipLo > d.ClipHi) (d.ClipLo, d.ClipHi) = (d.ClipHi, d.ClipLo);
        return d;
    }

    public static void Save(string path, CloudViewSettings s)
    {
        try { CloudConfigStore.Save(path, s); }   // 原子写（temp+rename）；失败静默=原 catch{} 语义
        catch { }
    }
}
