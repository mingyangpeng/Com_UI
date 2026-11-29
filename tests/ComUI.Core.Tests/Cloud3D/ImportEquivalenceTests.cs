using System;
using System.IO;
using ComUI.Domain.IO;
using ComUI.Plugin.Cloud3D;
using ComUI.Plugin.Cloud3D.Workbench;
using Xunit;

namespace ComUI.Core.Tests;

/// <summary>
/// D2 导入切换等价测试（像素门的数据级代理）：同一临时夹具文件分别跑
/// 现版 <see cref="CloudPointIO.LoadXyz"/> 与 Domain <see cref="XyzReader.Read"/>，
/// 断言点数 / xyz 数组 / rgb 数组完全一致——四类夹具（无色纯 XYZ / 混列缺色补 200 / 坏行跳过 /
/// 逗号 CSV），小夹具用<b>字面量期望值</b>断言（防新旧解析器同源恒真）。
/// 这就是"导入截图逐像素一致"的数据级等价证明；截图留待用户空闲统一回填（派工条款 3 挂账）。
/// 另含零拷贝实证（条款 2②）：导入帧数组 → 账本实体帧全程同引用。
/// 已知边界分歧（不在夹具内，如实上报）：坐标 NaN/Inf 行（现版照收、XyzReader 跳过）、
/// ≥6 列但颜色字节非法行（现版补 200 照收、XyzReader 整行跳过）——Domain 冻结（零改动），语义以 PM 预审裁定为准。
/// </summary>
public class ImportEquivalenceTests : IDisposable
{
    private readonly string _dir;

    public ImportEquivalenceTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "comui-import-equiv-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* 清理尽力而为 */ }
    }

    private string Write(string content, string ext = ".xyz")
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ext);
        File.WriteAllText(path, content);
        return path;
    }

    /// <summary>双解析器对拍：点数 / xyz / rgb 三项断言完全一致（等价判定核心）。</summary>
    private static void AssertEquivalent(string path)
    {
        var legacy = CloudPointIO.LoadXyz(path);
        var read = XyzReader.Read(path);

        Assert.Equal(legacy.Count, read.Frame.Count);
        Assert.Equal(legacy.Points, read.Frame.Xyz);
        Assert.Equal(legacy.ColorsRgb, read.Frame.ColorRgb);
    }

    // ==================== 夹具一：无色纯 XYZ（字面量期望值） ====================

    [Fact]
    public void Fixture1_PureXyz_NoColors_LiteralExpectations()
    {
        var path = Write("1 2 3\n4 5 6\n");
        var legacy = CloudPointIO.LoadXyz(path);
        var read = XyzReader.Read(path);

        // 字面量期望（防新旧解析器同源恒真）：2 点、坐标逐值、无颜色（不补 200）
        Assert.Equal(2, legacy.Count);
        Assert.Equal(new float[] { 1f, 2f, 3f, 4f, 5f, 6f }, legacy.Points);
        Assert.Null(legacy.ColorsRgb);
        Assert.Equal(2, read.Frame.Count);
        Assert.Equal(new float[] { 1f, 2f, 3f, 4f, 5f, 6f }, read.Frame.Xyz);
        Assert.Null(read.Frame.ColorRgb);
        Assert.False(read.Frame.Schema.Has("rgb"));

        // 新旧对拍 + 空行/注释行同跳
        AssertEquivalent(Write("1 2 3\n4 5 6\n"));
        AssertEquivalent(Write("# header\n\n1 2 3\n4 5 6\n\n"));
    }

    // ==================== 夹具二：混列缺色（补 200，字面量期望值） ====================

    [Fact]
    public void Fixture2_MixedColumns_MissingColors_Pad200_LiteralExpectations()
    {
        // 色行在前（sawColor 置位）→ 缺色行补 200,200,200（两解析器同语义：槽位与点数对齐）
        var path = Write("1 2 3 255 0 0\n4 5 6\n7 8 9 0 255 0\n");
        var legacy = CloudPointIO.LoadXyz(path);
        var read = XyzReader.Read(path);

        // 字面量期望：3 点；rgb = [255,0,0, 200,200,200, 0,255,0]
        Assert.Equal(3, legacy.Count);
        Assert.Equal(new float[] { 1f, 2f, 3f, 4f, 5f, 6f, 7f, 8f, 9f }, legacy.Points);
        Assert.Equal(new byte[] { 255, 0, 0, 200, 200, 200, 0, 255, 0 }, legacy.ColorsRgb);
        Assert.Equal(3, read.Frame.Count);
        Assert.Equal(new float[] { 1f, 2f, 3f, 4f, 5f, 6f, 7f, 8f, 9f }, read.Frame.Xyz);
        Assert.Equal(new byte[] { 255, 0, 0, 200, 200, 200, 0, 255, 0 }, read.Frame.ColorRgb);
        Assert.Equal(0, read.SkippedLines);

        AssertEquivalent(path);
    }

    // ==================== 夹具三：坏行跳过（计数一致、有效点一致） ====================

    [Fact]
    public void Fixture3_BadLines_SkippedWithCount()
    {
        // 坏行 = 坐标 token 不足 / 解析失败（两解析器同语义：跳过不中断）；注释与空行同跳
        var path = Write("# 注释\n\n1 2 3\nbad line\n5 6\n7 8 9\n");
        var legacy = CloudPointIO.LoadXyz(path);
        var read = XyzReader.Read(path);

        Assert.Equal(2, legacy.Count);
        Assert.Equal(2, read.Frame.Count);
        Assert.Equal(2, read.SkippedLines);   // "bad line" + "5 6"
        Assert.Equal(legacy.Points, read.Frame.Xyz);
        Assert.Null(read.Frame.ColorRgb);
    }

    // ==================== 夹具四：逗号分隔 CSV ====================

    [Fact]
    public void Fixture4_CommaSeparated_Csv()
    {
        var path = Write("10,20,30,255,128,0\n4,5,6\n", ".csv");
        var legacy = CloudPointIO.LoadXyz(path);
        var read = XyzReader.Read(path);

        // 首行带色 → 次行缺色补 200（两解析器同语义）
        Assert.Equal(2, legacy.Count);
        Assert.Equal(new float[] { 10f, 20f, 30f, 4f, 5f, 6f }, legacy.Points);
        Assert.Equal(new byte[] { 255, 128, 0, 200, 200, 200 }, legacy.ColorsRgb);
        Assert.Equal(2, read.Frame.Count);
        Assert.Equal(legacy.Points, read.Frame.Xyz);
        Assert.Equal(legacy.ColorsRgb, read.Frame.ColorRgb);
    }

    // ==================== 分隔符全家桶（空白/制表/分号）与导入路由等价 ====================

    [Fact]
    public void Separators_TabAndSemicolon_Equivalent()
    {
        AssertEquivalent(Write("1\t2\t3\n4\t5\t6\n"));
        AssertEquivalent(Write("1;2;3;9;9;9\n4;5;6\n"));
    }

    // ==================== 零拷贝实证（派工条款 2②）：导入帧 → 账本实体帧全程同引用 ====================

    [Fact]
    public void ZeroCopy_Frame_ToLedgerEntityFrame_SameReferences()
    {
        var read = XyzReader.Read(Write("1 2 3 255 0 0\n4 5 6\n7 8 9 0 255 0\n"));

        // ImportTool 生产链数据级复刻（D3c 单账本）：SetCloud 以帧数组直建文档实体帧
        // （CloudFrames.BuildFrame=零拷贝 Wrap，Pts=frame.Xyz / Col=frame.ColorRgb 引用透传）
        var entityFrame = CloudFrames.BuildFrame(read.Frame.Count, read.Frame.Xyz, read.Frame.ColorRgb);

        // ReferenceEquals 断言：全程共享底层数组（零拷贝，载荷不可变约定）
        Assert.True(ReferenceEquals(entityFrame.Xyz, read.Frame.Xyz), "实体帧 Xyz 须与导入帧 Xyz 同引用（零拷贝）");
        Assert.True(ReferenceEquals(entityFrame.ColorRgb, read.Frame.ColorRgb), "实体帧 rgb 须与导入帧 rgb 同引用（零拷贝）");
    }
}
