using System;
using ComUI.Plugin.Cloud3D.Workbench;
using Xunit;

namespace ComUI.Core.Tests;

/// <summary>
/// 载荷 → 零拷贝帧工厂测试（D3c：自 CloudMirrorTests.BuildFrame 断言迁移——镜像桥退役后
/// 帧构建保留为独立工厂 CloudFrames）。核心不变式延续：槽位按载荷存在性自适应 + 零拷贝
/// 共享（帧 Xyz/ColorRgb/Normals 与调用方数组同引用）。
/// 单账本不变式（原 CloudMirrorTests 主体）随双账本镜像退役自然消灭：账本=WorkbenchDocument
/// 单一来源，其不变式由 WorkbenchTests（Apply/Undo/Redo/Changed 序列）与 DocumentRenderMapperTests
/// （Changed→桥分派序列）锁定；消费方来源单一化由 grep 实证（D3c 收工汇报附 grep 零引用证据）。
/// </summary>
public class CloudFramesTests
{
    [Fact]
    public void BuildFrame_SchemaSlots_FollowPayload()
    {
        var withAll = CloudFrames.BuildFrame(3, new float[9], new byte[9], new float[9]);
        Assert.True(withAll.Schema.Has("rgb"));
        Assert.True(withAll.Schema.Has("normal"));
        Assert.Equal(3, withAll.Count);

        var xyzOnly = CloudFrames.BuildFrame(1, new float[3], null);
        Assert.False(xyzOnly.Schema.Has("rgb"));
        Assert.False(xyzOnly.Schema.Has("normal"));
        Assert.Null(xyzOnly.ColorRgb);
        Assert.Null(xyzOnly.Normals);

        var rgbOnly = CloudFrames.BuildFrame(2, new float[6], new byte[6]);
        Assert.True(rgbOnly.Schema.Has("rgb"));
        Assert.False(rgbOnly.Schema.Has("normal"));

        var nrmOnly = CloudFrames.BuildFrame(2, new float[6], null, new float[6]);
        Assert.False(nrmOnly.Schema.Has("rgb"));
        Assert.True(nrmOnly.Schema.Has("normal"));
    }

    [Fact]
    public void BuildFrame_ZeroCopy_SharesCallerArrays()
    {
        var pts = new float[] { 1, 2, 3, 4, 5, 6 };
        var col = new byte[] { 7, 8, 9, 10, 11, 12 };
        var nrm = new float[] { 0, 1, 0, 0, 1, 0 };
        var f = CloudFrames.BuildFrame(2, pts, col, nrm);
        Assert.True(ReferenceEquals(pts, f.Xyz), "帧 Xyz 须与调用方数组同引用（零拷贝）");
        Assert.True(ReferenceEquals(col, f.ColorRgb), "帧 rgb 须与调用方数组同引用（零拷贝）");
        Assert.True(ReferenceEquals(nrm, f.Normals), "帧 normal 须与调用方数组同引用（零拷贝）");
    }

    [Fact]
    public void BuildFrame_ShortSlots_TreatedAbsent()
    {
        // 颜色数组长度不足 3×count（载荷破损）：按缺失处理（不抛、槽位不存在）——
        // 原镜像 BuildFrame 同语义（col is not null && Length >= count*3）
        var f = CloudFrames.BuildFrame(2, new float[6], new byte[3]);
        Assert.False(f.Schema.Has("rgb"));
        Assert.Null(f.ColorRgb);
    }

    [Fact]
    public void BuildFrame_InvalidArgs_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => CloudFrames.BuildFrame(1, null!, null));
        Assert.Throws<ArgumentException>(() => CloudFrames.BuildFrame(2, new float[3], null));   // xyz 长度≠3×count
    }
}
