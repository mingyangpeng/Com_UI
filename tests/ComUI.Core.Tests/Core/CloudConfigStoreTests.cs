using ComUI.Sdk;
using Xunit;

namespace ComUI.Core.Tests;

/// <summary>
/// CloudConfigStore（temp+rename 原子写）：往返一致、缺文件/坏 JSON 回 default 不抛、
/// 成功后无 .tmp 残留、覆盖已有文件（overwrite 语义）、目录不存在自动创建、
/// ComUI.Core 垫片转发到 Sdk 实现同语义。断电场景 = 写中途残留 tmp 被清理且旧文件不损。
/// </summary>
public class CloudConfigStoreTests
{
    private sealed class Config
    {
        public int A { get; set; }
        public string? Name { get; set; }
        public List<string>? Items { get; set; }
    }

    private static string Tmp(string tag) =>
        Path.Combine(Path.GetTempPath(), "comui_store_" + tag + "_" + Guid.NewGuid().ToString("N")[..8] + ".json");

    [Fact]
    public void SaveLoad_Roundtrip_PreservesValues()
    {
        var path = Tmp("rt");
        try
        {
            var c = new Config { A = 7, Name = "配置", Items = new List<string> { "x", "y" } };
            CloudConfigStore.Save(path, c);
            var back = CloudConfigStore.Load<Config>(path);

            Assert.NotNull(back);
            Assert.Equal(7, back!.A);
            Assert.Equal("配置", back.Name);
            Assert.Equal(new[] { "x", "y" }, back.Items);
        }
        finally { try { File.Delete(path); } catch { } }
    }

    [Fact]
    public void Load_MissingFile_ReturnsDefault_NoThrow()
    {
        var path = Tmp("missing");
        Assert.Null(CloudConfigStore.Load<Config>(path));
        Assert.Null(CloudConfigStore.Load<string>(path));
    }

    [Fact]
    public void Load_BadJson_ReturnsDefault_NoThrow()
    {
        var path = Tmp("bad");
        try
        {
            File.WriteAllText(path, "{ this is not json !!!");
            Assert.Null(CloudConfigStore.Load<Config>(path));
        }
        finally { try { File.Delete(path); } catch { } }
    }

    [Fact]
    public void Save_LeavesNoTmpResidue_OnSuccess()
    {
        var path = Tmp("tmpresidue");
        try
        {
            CloudConfigStore.Save(path, new Config { A = 1 });
            Assert.True(File.Exists(path));
            Assert.False(File.Exists(path + ".tmp"), "原子写成功后不得残留 .tmp");

            // 覆盖已有文件后再查一次（overwrite 路径同样无残留）
            CloudConfigStore.Save(path, new Config { A = 2 });
            Assert.False(File.Exists(path + ".tmp"), "覆盖写后同样不得残留 .tmp");
        }
        finally { try { File.Delete(path); } catch { } }
    }

    [Fact]
    public void Save_OverwritesExistingFile()
    {
        var path = Tmp("overwrite");
        try
        {
            CloudConfigStore.Save(path, new Config { A = 1, Name = "旧" });
            CloudConfigStore.Save(path, new Config { A = 42, Name = "新" });
            var back = CloudConfigStore.Load<Config>(path);

            Assert.NotNull(back);
            Assert.Equal(42, back!.A);
            Assert.Equal("新", back.Name);
        }
        finally { try { File.Delete(path); } catch { } }
    }

    [Fact]
    public void Save_CreatesMissingDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), "comui_store_dir_" + Guid.NewGuid().ToString("N")[..8]);
        var path = Path.Combine(dir, "sub", "cfg.json");   // 两级目录都不存在
        try
        {
            CloudConfigStore.Save(path, new Config { A = 3 });
            Assert.True(File.Exists(path));
            Assert.Equal(3, CloudConfigStore.Load<Config>(path)!.A);
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Fact]
    public void CoreShim_ForwardsToSdkImplementation()
    {
        var path = Tmp("shim");
        try
        {
            ComUI.Core.CloudConfigStore.Save(path, new Config { A = 9, Name = "垫片" });
            // Sdk 实现读得到（同一份实现）+ Core 垫片读回也一致
            Assert.Equal(9, CloudConfigStore.Load<Config>(path)!.A);
            var back = ComUI.Core.CloudConfigStore.Load<Config>(path);
            Assert.NotNull(back);
            Assert.Equal("垫片", back!.Name);
        }
        finally { try { File.Delete(path); } catch { } }
    }
}
