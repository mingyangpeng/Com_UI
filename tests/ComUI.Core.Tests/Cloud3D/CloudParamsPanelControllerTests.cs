using ComUI.Plugin.Cloud3D;
using Xunit;

namespace ComUI.Core.Tests;

/// <summary>
/// B3 行为测试：CloudParamsPanelController 纯解析函数（自 Cloud3DView 私有逻辑提纯）——
/// 切片带/色带域成对解析（互换纠正 + 双端语义 + InvariantCulture/NumberStyles.Float 锁定）
/// 与视图设置捕获的可选数值语义（空/坏文本 → null）。
/// </summary>
public class CloudParamsPanelControllerTests
{
    [Fact]
    public void ParsePair_BothValid_SwapCorrected()
    {
        // 用户填反自动纠正（原 ApplyZClip/ApplyColorRange 的 Math.Min/Max 语义）
        var p = CloudParamsPanelController.ParsePair("2.5", "-1");
        Assert.True(p.LoOk);
        Assert.True(p.HiOk);
        Assert.Equal(-1, p.Min);
        Assert.Equal(2.5, p.Max);

        // 正常顺序保持不变
        var q = CloudParamsPanelController.ParsePair("-10.25", "88");
        Assert.True(q.LoOk && q.HiOk);
        Assert.Equal(-10.25, q.Min);
        Assert.Equal(88, q.Max);
    }

    [Fact]
    public void ParsePair_EitherInvalid_DisablesButKeepsPerSideState()
    {
        // 任一端无效（含空文本）→ 不启用（对应 SetZClip/SetEntityColorRange(null) 分支）
        var emptyLo = CloudParamsPanelController.ParsePair("", "1");
        Assert.False(emptyLo.LoOk);
        Assert.True(emptyLo.HiOk);

        var emptyHi = CloudParamsPanelController.ParsePair("1", "");
        Assert.True(emptyHi.LoOk);
        Assert.False(emptyHi.HiOk);

        var badLo = CloudParamsPanelController.ParsePair("abc", "1");
        Assert.False(badLo.LoOk);

        // 双端都坏 → 全关
        var allBad = CloudParamsPanelController.ParsePair("x", "y");
        Assert.False(allBad.LoOk);
        Assert.False(allBad.HiOk);
    }

    [Fact]
    public void ParsePair_InvariantCulture_NumberStylesFloat()
    {
        // 指数与首尾空白允许（NumberStyles.Float）；千分位逗号不允许（无 AllowThousands）
        var p = CloudParamsPanelController.ParsePair("1e2", " 2.5 ");
        Assert.True(p.LoOk && p.HiOk);
        Assert.Equal(2.5, p.Min);
        Assert.Equal(100, p.Max);

        Assert.False(CloudParamsPanelController.ParsePair("1,5", "2").LoOk);
        Assert.False(CloudParamsPanelController.ParsePair("１.5", "2").LoOk);   // 全角数字非 Invariant
    }

    [Fact]
    public void ParseOptionalNumber_EmptyOrBad_Null()
    {
        // 持久化捕获语义（原 SaveViewSettings 三元表达式）：空/坏 → null（留空=回退默认域）
        Assert.Null(CloudParamsPanelController.ParseOptionalNumber(""));
        Assert.Null(CloudParamsPanelController.ParseOptionalNumber("abc"));
        Assert.Null(CloudParamsPanelController.ParseOptionalNumber(null));

        Assert.Equal(1.5, CloudParamsPanelController.ParseOptionalNumber("1.5"));
        Assert.Equal(2.5, CloudParamsPanelController.ParseOptionalNumber(" 2.5 "));
        Assert.Equal(100, CloudParamsPanelController.ParseOptionalNumber("1e2"));
    }
}
