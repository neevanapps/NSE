using System.Text.Json;
using System.Text.Json.Serialization;

namespace NiftySignal.Trading.Llm;

/// <summary>Serializer options shared by the research data files (extracted from the research stack's Artifacts.cs; the LLM run writers stay in the research stack).</summary>
public static class Json
{
    public static readonly JsonSerializerOptions Compact = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        WriteIndented = false,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    public static readonly JsonSerializerOptions Indented = new(Compact) { WriteIndented = true };
}
