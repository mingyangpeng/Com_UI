using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using ComUI.Sdk;
using ComUI.Sdk.Native;

namespace ComUI.Plugin.NodeGraph;

/// <summary>
/// 算子 JSON 注册：扫描 comdll 下的 *.node.json，把「算法 DLL + JSON 声明」注册成算子库条目。
/// 声明内容：节点名称/分组/分类、输入输出端口（类型 image/cloud）、参数、入口方法。
/// 执行时按参数名绑定（输入端口按 name 注入、params 按 name 注入、CancellationToken/IProgress 自动注入），
/// 输出按属性路径从返回值取值（单输出可省略，直接用返回值）。
/// </summary>
public static class NodeJsonRegistry
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    // ==================== native 运行时信息（C++ 导出用） ====================

    /// <summary>native 算子源码描述（node.json "source" 字段）：导出 C++ 工程时按此拷贝真实源码。</summary>
    public sealed record NativeSourceMeta(string Dll, string Entry, List<string> Sources, List<string> Includes);

    /// <summary>已注册 native 算子的运行时元数据：Id → (DLL 相对名, 入口函数名)。</summary>
    private static readonly Dictionary<string, (string Dll, string Entry)> _nativeMeta = new();

    /// <summary>已注册 native 算子的源码元数据：Id → (DLL 名, 入口, 源文件相对 JSON 目录列表, 头文件搜索目录列表)。</summary>
    private static readonly Dictionary<string, NativeSourceMeta> _nativeSourceMeta = new();

    /// <summary>已注册算子的 node.json 所在目录：Id → 绝对路径（源码/程序集相对路径的解析基准）。</summary>
    private static readonly Dictionary<string, string> _jsonDirs = new();

    /// <summary>查算子 node.json 所在目录（源码相对路径基准）；未注册返回空串。</summary>
    public static string GetJsonDir(string defId) =>
        _jsonDirs.TryGetValue(defId, out var d) ? d : "";

    /// <summary>查 native 算子的 DLL 与入口（C++ 代码导出据此生成真实调用）；非 native 算子返回 null。</summary>
    public static (string Dll, string Entry)? TryGetNativeMeta(string defId) =>
        _nativeMeta.TryGetValue(defId, out var meta) ? meta : null;

    /// <summary>查 native 算子的源码清单（node.json source.files；未声明 = null，导出时回退 DLL 调用壳）。</summary>
    public static NativeSourceMeta? TryGetNativeSource(string defId) =>
        _nativeSourceMeta.TryGetValue(defId, out var meta) ? meta : null;

    public static IEnumerable<NodeDef> LoadFrom(string comdllRoot, Action<string> log)
    {
        var algoDir = Path.Combine(comdllRoot, "algo");
        if (!Directory.Exists(algoDir)) yield break;

        foreach (var file in Directory.EnumerateFiles(algoDir, "*.node.json", SearchOption.AllDirectories))
        {
            // 目录契约（C# + alg，无 AlgProject 中间层）：
            //   alg/output/*.node.json        = 部署目录（cpp 标注生成的声明 + DLL 同目录）——唯一运行时来源
            //   alg/integration/comui/*.json  = 子仓库自带参考声明，不注册（避免与 output 重复）
            // assembly（DLL 名）相对 alg/output；source.files（"integration/comui/…"、"src/…"）相对 alg 根。
            // DemoStitching 等外部注入算子仍以自身所在目录为基准。
            var rel = Path.GetRelativePath(algoDir, file).Replace('\\', '/');
            string dllDir, sourceDir;
            if (rel.StartsWith("alg/output/", StringComparison.OrdinalIgnoreCase))
            {
                var algRoot = Path.Combine(algoDir, "alg");
                dllDir = Path.Combine(algRoot, "output");
                sourceDir = algRoot;
            }
            else if (rel.StartsWith("alg/integration/comui/", StringComparison.OrdinalIgnoreCase))
                continue;
            else
                dllDir = sourceDir = Path.GetDirectoryName(file)!;

            NodeJson? json = null;
            try
            {
                json = JsonSerializer.Deserialize<NodeJson>(File.ReadAllText(file), JsonOptions);
            }
            catch (Exception ex)
            {
                log($"算子 JSON 解析失败 {Path.GetFileName(file)}: {ex.Message}");
            }
            if (json?.Node is null) continue;

            var def = Build(json, dllDir, sourceDir, log);
            if (def is not null)
            {
                _jsonDirs[json.Node.Id] = sourceDir;   // source.files 相对路径解析基准 = alg 子仓库根
                log($"算子(JSON)已注册: {json.Node.Name} <{json.Node.Id}> ← {Path.GetFileName(file)}");
                yield return def;
            }
        }
    }

    private static NodeDef? Build(NodeJson json, string dllDir, string sourceDir, Action<string> log)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(json.Node.Id) || string.IsNullOrWhiteSpace(json.Node.Name))
                throw new Exception("缺少 node.id / node.name");

            Assembly? asm = null;
            NativeAlgoInvoker? native = null;
            if (json.Runtime.Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            {
                var asmPath = Path.Combine(dllDir, json.Assembly);
                if (!File.Exists(asmPath)) throw new Exception($"找不到程序集 {json.Assembly}");
                asm = Assembly.LoadFrom(asmPath); // 默认上下文：重复加载自动复用
            }
            else if (json.Runtime.Equals("native", StringComparison.OrdinalIgnoreCase))
            {
                // native：C++ DLL + 统一 C ABI——加载时按 JSON 自动生成调用壳（宿主侧 marshal），第三方零 C# 代码
                var dllPath = Path.Combine(dllDir, json.Assembly);
                if (!File.Exists(dllPath)) throw new Exception($"找不到原生库 {json.Assembly}");
                native = new NativeAlgoInvoker(dllPath, json.Method ?? throw new Exception("runtime=native 需要 method"));
                _nativeMeta[json.Node.Id] = (json.Assembly, json.Method);   // C++ 导出用：DLL 名 + 入口
                if (json.Source is { } src)
                    _nativeSourceMeta[json.Node.Id] = new NativeSourceMeta(
                        json.Assembly, json.Method,
                        src.Files?.Where(f => !string.IsNullOrWhiteSpace(f)).ToList() ?? new List<string>(),
                        src.Includes?.Where(d => !string.IsNullOrWhiteSpace(d)).ToList() ?? new List<string>());
            }
            else
            {
                throw new Exception($"不支持的 runtime：{json.Runtime}（dotnet / native）");
            }

            MethodInfo? method = null;
            Type? type = null;
            if (asm is not null)
            {
                type = asm.GetType(json.Type ?? "", false)
                       ?? asm.GetTypes().FirstOrDefault(t => t.FullName == json.Type || t.Name == json.Type)
                       ?? throw new Exception($"找不到类型 {json.Type}");
                method = type.GetMethod(json.Method ?? "",
                                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance)
                            ?? throw new Exception($"找不到方法 {json.Type}.{json.Method}");
            }

            return new NodeDef
            {
                Id = json.Node.Id,
                Name = json.Node.Name,
                Category = string.IsNullOrWhiteSpace(json.Node.Category) ? "处理" : json.Node.Category,
                Group = string.IsNullOrWhiteSpace(json.Node.Group) ? "通用" : json.Node.Group,
                Description = string.IsNullOrWhiteSpace(json.Node.Description) ? null : json.Node.Description,
                Inputs = json.Inputs.Select(p => new PortDef { Name = p.Name, Type = ParseType(p.Type) }).ToArray(),
                Outputs = json.Outputs.Select(p => new PortDef { Name = p.Name, Type = ParseType(p.Type) }).ToArray(),
                Params = json.Params.Select(p => new AlgoParam
                {
                    Name = p.Name,
                    Label = string.IsNullOrWhiteSpace(p.Label) ? p.Name : p.Label,
                    Type = p.Type.Trim().ToLowerInvariant() switch
                    {
                        "number" => AlgoParamType.Number,
                        "int" => AlgoParamType.Int,
                        "text" or "string" => AlgoParamType.Text,
                        "bool" or "boolean" => AlgoParamType.Boolean,
                        "enum" => AlgoParamType.Enum,
                        "path" => AlgoParamType.Path,
                        _ => AlgoParamType.Text,
                    },
                    Default = ConvertDefault(p.Default, p.Type),
                    Options = p.Options?.ToArray(),
                    Min = p.Min,
                    Max = p.Max,
                    Description = string.IsNullOrWhiteSpace(p.Description) ? null : p.Description,
                }).ToArray(),
                Execute = native is not null
                    ? ctx => InvokeNative(json, native, ctx)
                    : ctx => Invoke(json, method!, type!, ctx),
            };
        }
        catch (Exception ex)
        {
            log($"算子 JSON 注册失败 [{json.Node.Id}] ({dllDir}): {ex.Message}");
            return null;
        }
    }

    private static PortType ParseType(string t) =>
        t.Trim().ToLowerInvariant() == "cloud" ? PortType.Cloud : PortType.Image;

    private static object? ConvertDefault(JsonElement el, string type)
    {
        if (el.ValueKind == JsonValueKind.Undefined || el.ValueKind == JsonValueKind.Null) return "";
        return type.Trim().ToLowerInvariant() switch
        {
            "number" => el.ValueKind == JsonValueKind.Number ? el.GetDouble() : double.TryParse(el.ToString(), out var d) ? d : 0,
            "int" => el.ValueKind == JsonValueKind.Number ? el.GetInt32() : int.TryParse(el.ToString(), out var i) ? i : 0,
            "bool" or "boolean" => el.ValueKind == JsonValueKind.True || el.ToString() == "true",
            _ => el.ToString(),
        };
    }

    /// <summary>native 执行：按 JSON 声明收集输入（按端口类型）与参数（按声明顺序），
    /// 经统一 C ABI 调用，输出按端口类型依次分发（image 端口取返回图像、cloud 取点云）。</summary>
    private static Dictionary<string, object?> InvokeNative(NodeJson json, NativeAlgoInvoker native, NodeRunContext ctx)
    {
        var images = new List<ImagePayload>();
        var clouds = new List<CloudPayload>();
        foreach (var port in json.Inputs)
        {
            if (!ctx.Inputs.TryGetValue(port.Name, out var frame) || frame is null)
                throw new Exception($"输入「{port.Name}」未连线或上游无产出");
            if (ParseType(port.Type) == PortType.Cloud)
            {
                if (frame is not CloudPayload c) throw new Exception($"输入「{port.Name}」需要点云，实际收到 {frame.GetType().Name}");
                clouds.Add(c);
            }
            else
            {
                if (frame is not ImagePayload img) throw new Exception($"输入「{port.Name}」需要图像，实际收到 {frame.GetType().Name}");
                images.Add(img);
            }
        }

        // 参数按 JSON 声明顺序取节点当前值（缺省回落 default）
        var values = new List<object?>();
        foreach (var p in json.Params)
            values.Add(ctx.Params.TryGetValue(p.Name, out var v) ? v : ConvertDefault(p.Default, p.Type));

        var (outImages, outClouds) = native.Run(values, images, clouds, out var opMessage);
        if (!string.IsNullOrWhiteSpace(opMessage))
            ctx.Log($"[消息] {opMessage}");   // 成功消息通道（量测统计/配准 fitness 等随行文本，manual_regist 先例）

        // 输出分发：image 端口依次消费返回图像，cloud 端口依次消费返回点云
        var dict = new Dictionary<string, object?>();
        int imgIdx = 0, cloudIdx = 0;
        foreach (var port in json.Outputs)
        {
            if (ParseType(port.Type) == PortType.Cloud)
            {
                if (cloudIdx >= outClouds.Count) throw new Exception($"输出「{port.Name}」需要点云，但算子只返回 {outClouds.Count} 个");
                dict[port.Name] = outClouds[cloudIdx++];
            }
            else
            {
                if (imgIdx >= outImages.Count) throw new Exception($"输出「{port.Name}」需要图像，但算子只返回 {outImages.Count} 个");
                dict[port.Name] = outImages[imgIdx++];
            }
        }
        return dict;
    }

    private static Dictionary<string, object?> Invoke(NodeJson json, MethodInfo method, Type type, NodeRunContext ctx)
    {
        var pars = method.GetParameters();
        var args = new object?[pars.Length];

        foreach (var p in pars)
        {
            // 1) 输入端口（JSON inputs：name 或 bind 对应方法参数名）
            var input = json.Inputs.FirstOrDefault(i =>
                (i.Bind ?? i.Name).Equals(p.Name, StringComparison.OrdinalIgnoreCase) ||
                i.Name.Equals(p.Name, StringComparison.OrdinalIgnoreCase));
            if (input != null)
            {
                if (!ctx.Inputs.TryGetValue(input.Name, out var frame) || frame is null)
                    throw new Exception($"输入「{input.Name}」未连线或上游无产出");
                args[p.Position] = ConvertTo(frame, p.ParameterType, p.Name);
                continue;
            }

            // 2) 框架注入
            if (p.ParameterType == typeof(CancellationToken)) { args[p.Position] = CancellationToken.None; continue; }
            if (p.ParameterType == typeof(IProgress<string>))
            {
                args[p.Position] = new Progress<string>(m => ctx.Log(m));
                continue;
            }

            // 3) 用户参数
            if (json.Params.Any(x => x.Name.Equals(p.Name, StringComparison.OrdinalIgnoreCase)))
            {
                args[p.Position] = ConvertTo(
                    ctx.Params.TryGetValue(p.Name, out var pv) ? pv : null,
                    p.ParameterType, p.Name);
                continue;
            }

            if (p.HasDefaultValue) { args[p.Position] = p.DefaultValue; continue; }
            throw new Exception($"无法绑定方法参数「{p.Name}」");
        }

        object? receiver = method.IsStatic ? null : Activator.CreateInstance(type);
        object? result;
        try
        {
            result = method.Invoke(receiver, args);
        }
        catch (TargetInvocationException tie)
        {
            throw tie.InnerException ?? tie;
        }

        if (result is Task task)
        {
            task.GetAwaiter().GetResult();
            var rp = task.GetType().GetProperty("Result");
            result = rp is not null && rp.CanRead ? rp.GetValue(task) : null;
        }

        // 输出：按端口取值。单输出且端口无对应属性 → 直接用返回值
        var dict = new Dictionary<string, object?>();
        foreach (var port in json.Outputs)
        {
            if (json.Outputs.Count == 1 && string.IsNullOrWhiteSpace(port.From))
            {
                dict[port.Name] = result;
                continue;
            }
            var path = string.IsNullOrWhiteSpace(port.From) ? port.Name : port.From;
            dict[port.Name] = ResolvePath(result, path);
        }
        return dict;
    }

    private static object ConvertTo(object? value, Type target, string name)
    {
        var t = Nullable.GetUnderlyingType(target) ?? target;
        try
        {
            if (value is null) return t.IsValueType ? Activator.CreateInstance(t)! : null!;
            if (t.IsInstanceOfType(value)) return value;
            if (t.IsEnum) return Enum.Parse(t, value.ToString()!, true);
            if (t == typeof(int)) return Convert.ToInt32(value);
            if (t == typeof(long)) return Convert.ToInt64(value);
            if (t == typeof(float)) return Convert.ToSingle(value);
            if (t == typeof(double)) return Convert.ToDouble(value);
            if (t == typeof(bool)) return Convert.ToBoolean(value);
            return Convert.ChangeType(value, t);
        }
        catch (Exception ex)
        {
            throw new Exception($"参数「{name}」值无法转换为 {t.Name}: {ex.Message}");
        }
    }

    private static object? ResolvePath(object? root, string path)
    {
        var cur = root;
        foreach (var part in path.Split('.', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (cur is null) return null;
            var prop = cur.GetType().GetProperty(part, BindingFlags.Public | BindingFlags.Instance);
            if (prop is null) throw new Exception($"结果对象缺少属性 {part}");
            cur = prop.GetValue(cur);
        }
        return cur;
    }

    // ==================== JSON 模型 ====================

    public sealed class NodeJson
    {
        [JsonPropertyName("node")] public NodeMeta Node { get; set; } = new();
        [JsonPropertyName("runtime")] public string Runtime { get; set; } = "dotnet";
        [JsonPropertyName("assembly")] public string Assembly { get; set; } = "";
        [JsonPropertyName("type")] public string? Type { get; set; }
        [JsonPropertyName("method")] public string? Method { get; set; }
        /// <summary>native 算子的源码声明（C++ 导出用）：files = 相对本 JSON 目录的源文件列表，includes = 头文件搜索目录。</summary>
        [JsonPropertyName("source")] public JsonSource? Source { get; set; }
        [JsonPropertyName("inputs")] public List<JsonPort> Inputs { get; set; } = new();
        [JsonPropertyName("outputs")] public List<JsonOut> Outputs { get; set; } = new();
        [JsonPropertyName("params")] public List<JsonParam> Params { get; set; } = new();
    }

    /// <summary>node.json "source" 字段：算子源码交付声明（后期算子库必须提供 C++ 源码）。</summary>
    public sealed class JsonSource
    {
        /// <summary>源文件列表（相对 node.json 所在目录，如 "../src/Point3DAlg/Point3DAlg_comui.cpp"）。</summary>
        [JsonPropertyName("files")] public List<string>? Files { get; set; }
        /// <summary>头文件搜索目录（相对 node.json 所在目录，导出工程 include_directories 用）。</summary>
        [JsonPropertyName("includes")] public List<string>? Includes { get; set; }
    }

    public sealed class NodeMeta
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("group")] public string? Group { get; set; }
        [JsonPropertyName("category")] public string? Category { get; set; }
        [JsonPropertyName("description")] public string? Description { get; set; }
    }

    public sealed class JsonPort
    {
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        /// <summary>方法参数名（缺省 = name）。</summary>
        [JsonPropertyName("bind")] public string? Bind { get; set; }
        [JsonPropertyName("type")] public string Type { get; set; } = "image";
    }

    public sealed class JsonOut
    {
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        /// <summary>返回值上的属性路径（缺省 = 端口名；单输出可省略）。</summary>
        [JsonPropertyName("from")] public string? From { get; set; }
        [JsonPropertyName("type")] public string Type { get; set; } = "image";
    }

    public sealed class JsonParam
    {
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("label")] public string? Label { get; set; }
        [JsonPropertyName("type")] public string Type { get; set; } = "number";
        [JsonPropertyName("default")] public JsonElement Default { get; set; }
        [JsonPropertyName("options")] public List<string>? Options { get; set; }
        [JsonPropertyName("min")] public double? Min { get; set; }
        [JsonPropertyName("max")] public double? Max { get; set; }
        [JsonPropertyName("description")] public string? Description { get; set; }
    }
}
