using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AzurPromiliaJP2SC.Services;

/// <summary>
/// 内置的补充译文（Resources/supplement_chs.json）：日服独有、国服没有的词条，
/// 以及必须按日服写法显示的内容（充值数量、著作权信息、Yostar 邮件等）。优先级高于国服文本。
/// </summary>
public sealed class SupplementText
{
    [JsonPropertyName("tables")]
    public Dictionary<string, Dictionary<string, string>> Tables { get; set; } = new();

    [JsonPropertyName("static")]
    public Dictionary<string, string> StaticText { get; set; } = new();

    public static SupplementText Load()
    {
        var asm = Assembly.GetExecutingAssembly();
        string name = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("supplement_chs.json", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("找不到内嵌资源 supplement_chs.json。");
        using Stream s = asm.GetManifestResourceStream(name)!;
        return JsonSerializer.Deserialize<SupplementText>(s) ?? new SupplementText();
    }
}
