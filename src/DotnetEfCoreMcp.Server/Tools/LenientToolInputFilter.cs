using System.Globalization;
using System.Text.Json;
using DotNetAgentSurface.Core;

namespace DotnetEfCoreMcp.Server.Tools;

/// <summary>Normalizes tool arguments that LLM callers quote (<c>"allowProduction": "true"</c>, <c>"limit": "5"</c>)
/// before binding, and replaces System.Text.Json's opaque conversion error for a boolean that cannot be
/// read with one that names the expected JSON type. The advertised input schema is unchanged.</summary>
public sealed class LenientToolInputFilter : OperationInvocationFilter
{
    public override ValueTask OnInvokingAsync(OperationInvocationFilterContext context)
    {
        if (context.Inputs is not IDictionary<string, JsonElement> inputs)
        {
            return default;
        }

        foreach (var parameter in context.Operation.Parameters)
        {
            if (parameter.IsAmbient
                || !TryGetKey(inputs, parameter.Name, out var key)
                || inputs[key] is not { ValueKind: JsonValueKind.String } value)
            {
                continue;
            }

            var type = Nullable.GetUnderlyingType(parameter.ParameterType) ?? parameter.ParameterType;
            var text = value.GetString()?.Trim() ?? string.Empty;

            if (type == typeof(bool))
            {
                inputs[key] = bool.TryParse(text, out var flag)
                    ? JsonSerializer.SerializeToElement(flag)
                    : throw new OperationBindingException(
                        $"Input '{parameter.Name}' for operation '{context.Operation.Name}' must be a JSON boolean (true or false, unquoted); got the string \"{value.GetString()}\".");
            }
            else if (IsNumeric(type))
            {
                inputs[key] = TryConvertNumber(type, text) is { } number
                    ? number
                    : throw new OperationBindingException(
                        $"Input '{parameter.Name}' for operation '{context.Operation.Name}' must be a JSON number ({type.Name}); got the string \"{value.GetString()}\".");
            }
        }

        return default;
    }

    private static JsonElement? TryConvertNumber(Type type, string text)
    {
        const NumberStyles integer = NumberStyles.AllowLeadingSign;
        var culture = CultureInfo.InvariantCulture;

        if (type == typeof(int)) return int.TryParse(text, integer, culture, out var i) ? JsonSerializer.SerializeToElement(i) : null;
        if (type == typeof(long)) return long.TryParse(text, integer, culture, out var l) ? JsonSerializer.SerializeToElement(l) : null;
        if (type == typeof(short)) return short.TryParse(text, integer, culture, out var s) ? JsonSerializer.SerializeToElement(s) : null;
        if (type == typeof(sbyte)) return sbyte.TryParse(text, integer, culture, out var sb) ? JsonSerializer.SerializeToElement(sb) : null;
        if (type == typeof(byte)) return byte.TryParse(text, integer, culture, out var b) ? JsonSerializer.SerializeToElement(b) : null;
        if (type == typeof(uint)) return uint.TryParse(text, integer, culture, out var ui) ? JsonSerializer.SerializeToElement(ui) : null;
        if (type == typeof(ulong)) return ulong.TryParse(text, integer, culture, out var ul) ? JsonSerializer.SerializeToElement(ul) : null;
        if (type == typeof(ushort)) return ushort.TryParse(text, integer, culture, out var us) ? JsonSerializer.SerializeToElement(us) : null;
        if (type == typeof(decimal)) return decimal.TryParse(text, NumberStyles.Float, culture, out var m) ? JsonSerializer.SerializeToElement(m) : null;
        if (type == typeof(float)) return float.TryParse(text, NumberStyles.Float, culture, out var f) && float.IsFinite(f) ? JsonSerializer.SerializeToElement(f) : null;
        return double.TryParse(text, NumberStyles.Float, culture, out var d) && double.IsFinite(d) ? JsonSerializer.SerializeToElement(d) : null;
    }

    private static bool TryGetKey(IDictionary<string, JsonElement> inputs, string name, out string key)
    {
        key = inputs.Keys.FirstOrDefault(candidate => string.Equals(candidate, name, StringComparison.OrdinalIgnoreCase)) ?? string.Empty;
        return key.Length > 0;
    }

    private static bool IsNumeric(Type type) =>
        type == typeof(int) || type == typeof(long) || type == typeof(short) || type == typeof(double)
        || type == typeof(float) || type == typeof(decimal) || type == typeof(byte);
}

