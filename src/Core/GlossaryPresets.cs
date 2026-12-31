namespace WTG0.SelectionProbe.Core;

public sealed record GlossaryPreset(string Id, string DisplayName, string PromptHint)
{
    public override string ToString() => DisplayName;
}

public static class GlossaryPresets
{
    public const string GeneralId = "general";
    public const string ArchitectureId = "architecture";
    public const string CsAiId = "cs_ai";

    public static IReadOnlyList<GlossaryPreset> All { get; } =
    [
        new(GeneralId, "通用", "保持自然克制的中文学术与日常表达，不强加专业术语偏置。"),
        new(ArchitectureId, "建筑与空间",
            "优先采用建筑学与空间设计术语：scale→尺度/比例、elevation→立面、facade→立面/表皮、courtyard→院落、tectonic→建构、typology→类型学、porosity→孔隙率/渗透性、section→剖面、plinth→基座、vernacular→乡土建筑。"),
        new(CsAiId, "计算机与 AI",
            "优先采用计算机与人工智能术语：token→词元/令牌、latency→延迟、embedding→嵌入向量、inference→推理、quantization→量化、throughput→吞吐量、attention→注意力机制、context window→上下文窗口、prompt→提示词、grounding→事实锚定。")
    ];

    public static GlossaryPreset Find(string? id) =>
        All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) ?? All[0];
}
