using System.IO;
using System.Text.Json;

namespace ComUI.Sdk;

/// <summary>
/// 配置 JSON 持久化共享工具（temp+rename 原子写）。实现随 Sdk 单份加载，插件（独立
/// PluginLoadContext）与宿主共用同一份——同 AppPaths 下沉先例（2026-11-22；插件编译期
/// 只依赖 Sdk，故实现落 Sdk、ComUI.Core.Config.CloudConfigStore 留逐成员转发垫片）。
/// <para>Load 容错语义：文件不存在 / 坏 JSON / 类型不符 → 返回 default，不抛异常（既有容错语义）。</para>
/// <para>Save 原子写语义：目录不存在则创建 → 写 path.tmp → File.Move(tmp, path, overwrite:true)
/// （Windows 原子替换）→ finally 清理残留 tmp。断电/崩溃只会留下待清理的 tmp，
/// 不会留下写了一半的目标文件（配置文件最坏丢本次更新，不损坏旧内容）。</para>
/// </summary>
public static class CloudConfigStore
{
    /// <summary>读容错选项：与既有配置读取一致（大小写不敏感 + JSONC 注释/尾逗号容忍）。</summary>
    private static readonly JsonSerializerOptions ReadOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>写序列化选项：与既有配置写盘一致（缩进 + 中文不转义）。</summary>
    private static readonly JsonSerializerOptions WriteOpts = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>容错读取：文件不存在 / 坏 JSON / 类型不符返回 default(T)，不抛异常。</summary>
    public static T? Load<T>(string path)
    {
        try
        {
            if (!File.Exists(path)) return default;
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), ReadOpts);
        }
        catch { return default; }
    }

    /// <summary>temp+rename 原子写：目录不存在则创建 → 写 path.tmp → 原子替换目标 → finally 清理残留 tmp。</summary>
    public static void Save<T>(string path, T value)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(value, WriteOpts));
            File.Move(tmp, path, overwrite: true);   // Windows 原子替换（REPLACE_EXISTING）
        }
        finally
        {
            // 残留 tmp 清理（Move 成功=无残留；失败=清掉半截 tmp）。独立 try：不掩盖原异常。
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }
}
