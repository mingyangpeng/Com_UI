using ComUI.Plugin.Cloud3D;
using Xunit;

namespace ComUI.Core.Tests;

/// <summary>
/// V3 行为测试：CloudToolbarController 的持久化语义（与 Cloud3DView 时代行为 1:1）——
/// Save/Load 往返、组序合并语义（已保存交集在前+未登记组默认序续后）、Hidden 字段持久化。
/// </summary>
public class CloudToolbarControllerTests : IDisposable
{
    private readonly string _path;
    private int _statusCalls;

    public CloudToolbarControllerTests()
    {
        _path = Path.Combine(Path.GetTempPath(), $"tool_groups_{Guid.NewGuid():N}.json");
    }

    public void Dispose()
    {
        try { File.Delete(_path); } catch { }
    }

    private CloudToolbarController Make() => new(
        msg => Interlocked.Increment(ref _statusCalls),
        () => new Dictionary<string, List<(string Icon, string Tip, Action Click)>>
        {
            ["视图"] = new() { ("m1", "t1", () => { }) },
            ["选取"] = new() { ("m2", "t2", () => { }) },
            ["处理"] = new() { ("m3", "t3", () => { }) },
        },
        () => { },
        (icon, btn) => { },
        _path);

    [Fact]
    public void SaveLoad_Roundtrip_OrderAndHidden()
    {
        var c = Make();
        c.LoadToolOrder();                                   // 文件不存在=首次运行 no-op（豁免语义）
        Assert.Equal(new[] { "视图", "选取", "量测", "配准", "处理", "文件", "算子" }, c.GroupOrderView);
        Assert.Empty(c.HiddenGroupsView);

        var json = """{ "Order": ["处理", "视图"], "Hidden": ["算子"] }""";
        File.WriteAllText(_path, json);

        var c2 = Make();
        c2.LoadToolOrder();
        // 合并语义：已保存且在默认表内的组按保存序在前；未保存组按默认序续后
        Assert.Equal(new[] { "处理", "视图", "选取", "量测", "配准", "文件", "算子" }, c2.GroupOrderView);
        Assert.Contains("算子", c2.HiddenGroupsView);

        c2.SaveToolOrder();                                  // 写回后重新载入=往返一致
        var c3 = Make();
        c3.LoadToolOrder();
        Assert.Equal(c2.GroupOrderView, c3.GroupOrderView);
        Assert.Equal(c2.HiddenGroupsView, c3.HiddenGroupsView);
    }

    [Fact]
    public void Load_SavedOrder_UnknownAndMissing_GroupsMerge()
    {
        // 保存序含未知组（不在工厂/默认表）+ 缺失部分默认组：交集保持、未知组忽略、缺失组默认序续后
        var json = """{ "Order": ["处理", "幽灵组", "视图"], "Hidden": [] }""";
        File.WriteAllText(_path, json);
        var c = Make();
        c.LoadToolOrder();
        Assert.Equal(new[] { "处理", "视图", "选取", "量测", "配准", "文件", "算子" }, c.GroupOrderView);
        Assert.DoesNotContain("幽灵组", c.GroupOrderView);
    }

    [Fact]
    public void Load_CorruptJson_ReportsViaStatus_NoThrow()
    {
        File.WriteAllText(_path, "{ not valid json !!");
        Make().LoadToolOrder();                              // 不抛异常
        Assert.True(_statusCalls >= 1);                      // 解析失败经 SetStatus 反馈（W4 审计语义）
    }
}
