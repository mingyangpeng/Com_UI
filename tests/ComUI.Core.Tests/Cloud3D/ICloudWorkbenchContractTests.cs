using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Avalonia.Controls;
using ComUI.Plugin.Cloud3D;
using ComUI.Plugin.Cloud3D.Workbench;
using Xunit;

namespace ComUI.Core.Tests;

/// <summary>
/// B4 契约锁定（G3 判定物）：ICloudWorkbench/IRenderBridge 蓝图 §3.4 成员面定型
/// （D2 接管：Document 成员已落地，成员集到此定型——显式断言防意外膨胀）、公共表面禁 OpenTK 类型
/// （PM 预审：插件自含 OpenTK 副本，跨 ALC 公共面类型身份分裂）、组合根实现三接口、
/// Toolbar/Panel 构造收敛后的 workbench 注入路径。
/// </summary>
public class ICloudWorkbenchContractTests
{
    private static string[] MemberNames(Type t, Func<MemberInfo, bool> filter)
        => t.GetMembers().Where(filter).Select(m => m.Name).OrderBy(n => n).ToArray();

    private static bool Declared(MemberInfo m, Type t)
        => m.DeclaringType == t;

    [Fact]
    public void IRenderBridge_Exactly_Five_Operations()
    {
        var ops = MemberNames(typeof(IRenderBridge), m => m.MemberType == MemberTypes.Method && Declared(m, typeof(IRenderBridge)));
        Assert.Equal(new[] { "ApplySelection", "ApplyStyle", "ApplyTransform", "RemoveVisual", "UploadFrame" }, ops);
    }

    [Fact]
    public void ICloudWorkbench_Members_Locked()
    {
        Assert.Equal(new[] { "Document", "Render", "WorkingEntity" },
            MemberNames(typeof(ICloudWorkbench), m => m.MemberType == MemberTypes.Property && Declared(m, typeof(ICloudWorkbench))));
        Assert.Equal(new[] { "RequestDraw", "SetStatus" },
            MemberNames(typeof(ICloudWorkbench), m => m.MemberType == MemberTypes.Method && Declared(m, typeof(ICloudWorkbench))
                && !((MethodInfo)m).IsSpecialName));   // 属性/事件访问器（get_/set_/add_/remove_）不算方法成员
        Assert.Equal(new[] { "WorkbenchRefresh" },
            MemberNames(typeof(ICloudWorkbench), m => m.MemberType == MemberTypes.Event && Declared(m, typeof(ICloudWorkbench))));

        // D2 接管落地（2026-11-22）：蓝图 §3.4 成员集到此定型（Document/Render/WorkingEntity/SetStatus/
        // RequestDraw/WorkbenchRefresh）——再增删成员须走派工评审
        Assert.NotNull(typeof(ICloudWorkbench).GetProperty("Document"));
    }

    [Fact]
    public void Workbench_PublicSurface_NoOpenTK_Types()
    {
        // PM 预审规则：公共表面签名禁暴露 OpenTK 类型（Origin3 排雷同源）
        foreach (var t in new[] { typeof(ICloudWorkbench), typeof(IRenderBridge) })
            foreach (var rt in ReferencedSignatureTypes(t))
            {
                var ns = rt.Namespace ?? "";
                Assert.False(ns.StartsWith("OpenTK", StringComparison.Ordinal),
                    $"{t.Name} 公共表面暴露 OpenTK 类型：{rt.FullName}");
            }
    }

    private static System.Collections.Generic.IEnumerable<Type> ReferencedSignatureTypes(Type t)
    {
        foreach (var m in t.GetMethods().Where(m => m.DeclaringType == t))
        {
            yield return m.ReturnType;
            foreach (var p in m.GetParameters()) yield return p.ParameterType;
        }
        foreach (var p in t.GetProperties().Where(p => p.DeclaringType == t))
            yield return p.PropertyType;
        foreach (var e in t.GetEvents().Where(e => e.DeclaringType == t))
            yield return e.EventHandlerType!;
    }

    [Fact]
    public void Cloud3DView_Implements_Workbench_Contract()
    {
        Assert.True(typeof(ICloudWorkbench).IsAssignableFrom(typeof(Cloud3DView)));
        Assert.True(typeof(IRenderBridge).IsAssignableFrom(typeof(Cloud3DView)));
        Assert.True(typeof(ICloudWorkbenchView).IsAssignableFrom(typeof(Cloud3DView)));   // 过渡面（internal）
    }

    [Fact]
    public void Toolbar_WorkbenchCtor_StatusThroughWorkbench()
    {
        var path = Path.Combine(Path.GetTempPath(), $"tool_groups_wbctor_{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, "{ not valid json !!");
            var wb = new FakeWorkbench();
            var c = new CloudToolbarController(wb, () => new System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<(string Icon, string Tip, Action Click)>>(), () => { }, (icon, btn) => { }, path);
            c.LoadToolOrder();                                   // 坏 JSON 不抛、经工作台 SetStatus 反馈（W4 审计语义）
            Assert.True(wb.Status.Count >= 1);
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    [Fact]
    public void Panel_WorkbenchCtor_DefaultPerspective()
    {
        var wb = new FakeWorkbench();
        var panel = new CloudParamsPanelController(new Control(), null!, wb);
        Assert.False(panel.IsOrtho);   // 默认透视（投影状态归面板控制器，B3 锚点）
    }
}
