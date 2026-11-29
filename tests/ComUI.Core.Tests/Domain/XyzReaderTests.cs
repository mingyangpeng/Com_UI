using ComUI.Domain.IO;
using ComUI.Domain.Points;
using Xunit;

namespace ComUI.Core.Tests;

/// <summary>
/// Domain·XyzReader 语义（v3 对齐现版 CloudPointIO，PM 预审 2026-11-22 裁定）：
/// 正常读取（含 RGB）、空行/注释跳过、**坏行跳行计数不抛**、四分隔符（空白/逗号/分号/制表）、
/// 混行列补白 200、整文件级异常（零有效点才抛 InvalidPointFileException）。临时文件自清理。
/// </summary>
public class XyzReaderTests : IDisposable
{
    private readonly string _dir;

    public XyzReaderTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "comui-xyz-reader-tests-" + Guid.NewGuid().ToString("N"));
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

    [Fact]
    public void Read_ValidWithColors()
    {
        var path = Write("# comment\n0 0 0 255 128 0\n1 2 3.5 10 20 30\n\n");
        var r = XyzReader.Read(path);
        var f = r.Frame;

        Assert.Equal(0, r.SkippedLines);
        Assert.Equal(2, f.Count);
        Assert.True(f.Schema.Has("rgb"));
        Assert.Equal(new[] { 0f, 0f, 0f, 1f, 2f, 3.5f }, f.Xyz);
        Assert.Equal(new byte[] { 255, 128, 0, 10, 20, 30 }, f.ColorRgb);
        Assert.Equal(new OpenTK.Mathematics.Vector3(1, 2, 3.5f), f.Bounds.Max);
        Assert.Equal(OpenTK.Mathematics.Vector3.Zero, f.Bounds.Min);
    }

    [Fact]
    public void Read_NoColors_SchemaIsXyzOnly()
    {
        var path = Write("0 0 0\n1 1 1\n");
        var r = XyzReader.Read(path);
        Assert.Equal(2, r.Frame.Count);
        Assert.False(r.Frame.Schema.Has("rgb"));
        Assert.Null(r.Frame.ColorRgb);
    }

    [Fact]
    public void Read_SkipsEmptyLines()
    {
        var path = Write("\n\n   \n\t\n0 0 0\n\n1 1 1\n\n");
        var r = XyzReader.Read(path);
        Assert.Equal(2, r.Frame.Count);
        Assert.Equal(0, r.SkippedLines);   // 空行/注释不计坏行（与现版一致）
    }

    [Fact]
    public void Read_BadLine_SkippedAndCounted()
    {
        // 坏行跳行计数不抛（现版语义，PM 裁定）——好点照常成帧
        var path = Write("0 0 0\n1 2 x\n3 4 5\n");
        var r = XyzReader.Read(path);
        Assert.Equal(2, r.Frame.Count);
        Assert.Equal(1, r.SkippedLines);
    }

    [Fact]
    public void Read_TooFewComponents_Skipped()
    {
        var path = Write("1 2\n5 5 5\n");
        var r = XyzReader.Read(path);
        Assert.Equal(1, r.Frame.Count);
        Assert.Equal(1, r.SkippedLines);
    }

    [Fact]
    public void Read_AllBadLines_ThrowsInvalidPointFileException()
    {
        // 整文件级异常：零有效点（空文件/全部坏行）才抛
        var path = Write("1 2 x\n5\n");
        var ex = Assert.Throws<InvalidPointFileException>(() => XyzReader.Read(path));
        Assert.Contains("有效点", ex.Message);
    }

    [Fact]
    public void Read_BadColorByte_KeepsPoint_FillsGrey200()
    {
        // PM 裁定 ②：坐标好的行颜色字节非法（300）→ 保点 + **整行色填 200**（现版 L47-55 else 分支
        // 语义逐字一致：任一分量非法即整行占位色），不跳行不计 skipped
        var path = Write("0 0 0 1 2 300\n5 5 5 10 20 30\n");
        var r = XyzReader.Read(path);
        Assert.Equal(2, r.Frame.Count);
        Assert.Equal(0, r.SkippedLines);
        Assert.Equal(new byte[] { 200, 200, 200, 10, 20, 30 }, r.Frame.ColorRgb);
    }

    [Fact]
    public void Read_NoValidPoints_Throws()
    {
        var path = Write("\n# only comments\n\n");
        Assert.Throws<InvalidPointFileException>(() => XyzReader.Read(path));
    }

    [Fact]
    public void Read_MixedColorLines_PadsGrey200()
    {
        // 补白 200（现版 CloudPointIO 语义，PM 裁定：255 属用户可见变更须走裁决）
        var path = Write("0 0 0 255 0 0\n1 1 1\n");
        var f = XyzReader.Read(path).Frame;
        Assert.Equal(2, f.Count);
        Assert.NotNull(f.ColorRgb);
        Assert.Equal(new byte[] { 255, 0, 0, 200, 200, 200 }, f.ColorRgb);

        var path2 = Write("0 0 0\n1 1 1 255 0 0\n");
        var f2 = XyzReader.Read(path2).Frame;
        Assert.Equal(new byte[] { 200, 200, 200, 255, 0, 0 }, f2.ColorRgb);
    }

    [Fact]
    public void Read_AcceptsCommaAndSemicolonSeparators()
    {
        // 四分隔符（现版）：空白/逗号/分号/制表——逗号 CSV 直读（PM 裁定：窄化=砍格式）
        var path = Write("0,0,0\n1;2;3.5\n4\t5\t6\n");
        var r = XyzReader.Read(path);
        Assert.Equal(3, r.Frame.Count);
        Assert.Equal(new[] { 0f, 0f, 0f, 1f, 2f, 3.5f, 4f, 5f, 6f }, r.Frame.Xyz);
    }
}
