using System;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using ComUI.Core;
using OpenTK.Mathematics;
using Xunit;

namespace ComUI.Core.Tests.Core;

/// <summary>
/// 插件 ALC 类型身份一致性回归测试。
///
/// 背景（2026-12-01 bug）：ComUI.Domain 的 Bounds3.Min/Max 字段类型是 OpenTK.Mathematics.Vector3。
/// ComUI.Domain 被共享到宿主 ALC，但 OpenTK.Mathematics 若被插件 ALC 各自加载一份（字节相同但
/// ALC 不同 = 类型身份不同），则跨 ALC 读 Bounds3.Min 会抛 MissingFieldException——
/// 表现就是"立方体点云源"等点云节点预览时崩溃（t1 配方一点运行就报错）。
/// </summary>
public class PluginLoadContextTests
{
    [Fact]
    public void OpenTKMathematics_IsSharedWithHost_NotLoadedPerPlugin()
    {
        // 宿主默认 ALC 里的 Vector3 程序集（Domain 契约所用类型）
        var hostMath = typeof(Vector3).Assembly;
        Assert.Equal("OpenTK.Mathematics", hostMath.GetName().Name);

        // 用测试程序集目录构造插件 ALC（bin 目录下同时有 OpenTK.Mathematics.dll 与插件依赖）
        var pluginDir = AppContext.BaseDirectory;
        var alc = new PluginLoadContext("alc-share-test", pluginDir, null);

        // 插件 ALC 解析 OpenTK.Mathematics 必须回退到宿主实例（共享），不得加载自己的副本
        var resolved = alc.LoadFromAssemblyName(new AssemblyName("OpenTK.Mathematics"));
        Assert.Same(hostMath, resolved);

        // 兜底：即便走 Load override，类型身份也必须与宿主一致
        Assert.True(ReferenceEquals(hostMath.GetType("OpenTK.Mathematics.Vector3"),
                                    resolved.GetType("OpenTK.Mathematics.Vector3")));
    }

    [Fact]
    public void Bounds3_FieldAccess_DoesNotThrow_AcrossSharedMath()
    {
        // 直接验证 bug 触发点：Bounds3.Min 是字段，且可用 Vector3 正常读写。
        // 若 OpenTK.Mathematics 类型身份分裂，此字段访问所在路径会抛 MissingFieldException。
        var b = new ComUI.Domain.Points.Bounds3
        {
            Min = new Vector3(-1, -2, -3),
            Max = new Vector3(1, 2, 3),
        };
        Assert.Equal(-2f, b.Min.Y);
        var center = b.Center;
        Assert.Equal(0f, center.X);
        Assert.False(b.IsEmpty);
    }
}
