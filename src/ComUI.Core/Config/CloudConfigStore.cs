namespace ComUI.Core;

/// <summary>
/// 兼容垫片：CloudConfigStore 实现已随 Sdk 承载（2026-11-22，V4）——插件（独立
/// PluginLoadContext）编译期只依赖 ComUI.Sdk，原子写实现落 Sdk 才能与宿主共用一份
/// （同 AppPaths 下沉先例：Sdk/AppPaths.cs + 本文件同款垫片）。
/// 本类逐成员委托到 <see cref="Sdk.CloudConfigStore"/>；宿主侧按设计文档
/// （docs/ARCHITECTURE-DESIGN.md B6「Core 新增 CloudConfigStore」）引用本命名空间零迁移成本。
/// </summary>
public static class CloudConfigStore
{
    /// <summary>容错读取：文件不存在 / 坏 JSON / 类型不符返回 default(T)，不抛异常。</summary>
    public static T? Load<T>(string path) => Sdk.CloudConfigStore.Load<T>(path);

    /// <summary>temp+rename 原子写：目录不存在则创建 → 写 path.tmp → 原子替换目标 → finally 清理残留 tmp。</summary>
    public static void Save<T>(string path, T value) => Sdk.CloudConfigStore.Save<T>(path, value);
}
