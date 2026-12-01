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
                    ? JsonDocument.Parse(flag ? "true" : "false").RootElement.Clone()
                    : throw new OperationBindingException(
                        $"Input '{parameter.Name}' for operation '{context.Operation.Name}' must be a JSON boolean (true or false, unquoted); got the string \"{value.GetString()}\".");
            }
            else if (IsNumeric(type) && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            {
                inputs[key] = JsonDocument.Parse(text).RootElement.Clone();
            }
        }

        return default;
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
