using System.Reflection;
using ComUI.Sdk;
using Xunit;

namespace ComUI.Core.Tests;

/// <summary>
/// BusTopics 主题注册表锁值测试（阴性验证纪律）：逐常量断言「字符串字面量」而非引用常量——
/// 有人改了常量串而调用点/契约方（comdll 算法侧按字面量发布主题）未同步时，本测试当场红。
/// 另以反射遍历全部常量：锁「无重复值」（主题即契约，重复=静默串台）与「无空值」。
/// </summary>
public class BusTopicsTests
{
    // —— 7 个约定主题，期望值一律写字面量（期望侧绝不引用常量，防同源漂移自证） ——

    [Fact]
    public void CloudMerged_IsContractLiteral() => Assert.Equal("cloud/merged", BusTopics.CloudMerged);

    [Fact]
    public void CloudRemoved_IsContractLiteral() => Assert.Equal("cloud/removed", BusTopics.CloudRemoved);

    [Fact]
    public void ImageStitched_IsContractLiteral() => Assert.Equal("image/stitched", BusTopics.ImageStitched);

    [Fact]
    public void AlgoLocked_IsContractLiteral() => Assert.Equal("algo/locked", BusTopics.AlgoLocked);

    [Fact]
    public void AlgoSaved_IsContractLiteral() => Assert.Equal("algo/saved", BusTopics.AlgoSaved);

    [Fact]
    public void PipelineNew_IsContractLiteral() => Assert.Equal("pipeline/new", BusTopics.PipelineNew);

    [Fact]
    public void PipelineOpen_IsContractLiteral() => Assert.Equal("pipeline/open", BusTopics.PipelineOpen);

    [Fact]
    public void AllTopicConstants_NoDuplicateOrEmptyValues()
    {
        var fields = typeof(BusTopics).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (Name: f.Name, Value: (string)f.GetRawConstantValue()!))
            .ToList();

        Assert.True(fields.Count >= 7, $"注册表应至少含 7 个约定主题常量，实际 {fields.Count}");

        var dupes = fields.GroupBy(f => f.Value).Where(g => g.Count() > 1)
            .Select(g => $"{g.Key} <- {string.Join("/", g.Select(x => x.Name))}").ToList();
        Assert.True(dupes.Count == 0, $"主题串重复（契约串台）：{string.Join("; ", dupes)}");

        var empties = fields.Where(f => string.IsNullOrWhiteSpace(f.Value)).Select(f => f.Name).ToList();
        Assert.True(empties.Count == 0, $"主题串为空：{string.Join(", ", empties)}");
    }
}
