using System.Text.Json;
using System.Text.Json.Nodes;

namespace YajarvisHub;

/// <summary>Safe numeric JSON helpers that never throw on int↔double token mismatches.</summary>
public static class JsonUtil
{
    public static double AsDouble(JsonNode? node, double fallback = 0.0)
    {
        if (node is not JsonValue jv) return fallback;
        if (jv.TryGetValue<double>(out var d)) return d;
        if (jv.TryGetValue<int>(out var i)) return i;
        if (jv.TryGetValue<long>(out var l)) return l;
        if (jv.TryGetValue<float>(out var f)) return f;
        if (jv.TryGetValue<decimal>(out var m)) return (double)m;
        if (jv.TryGetValue<string>(out var s) && double.TryParse(s, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var ps))
            return ps;
        return fallback;
    }

    public static int AsInt(JsonNode? node, int fallback = 0)
    {
        if (node is not JsonValue jv) return fallback;
        if (jv.TryGetValue<int>(out var i)) return i;
        if (jv.TryGetValue<long>(out var l)) return (int)Math.Clamp(l, int.MinValue, int.MaxValue);
        if (jv.TryGetValue<double>(out var d)) return (int)Math.Round(d);
        if (jv.TryGetValue<string>(out var s) && int.TryParse(s, out var ps)) return ps;
        return fallback;
    }

    public static int? AsNullableInt(JsonNode? node)
    {
        if (node is not JsonValue jv) return null;
        if (jv.TryGetValue<int>(out var i)) return i;
        if (jv.TryGetValue<long>(out var l)) return (int)l;
        if (jv.TryGetValue<double>(out var d)) return (int)Math.Round(d);
        if (jv.TryGetValue<string>(out var s) && int.TryParse(s, out var ps)) return ps;
        return null;
    }
}
