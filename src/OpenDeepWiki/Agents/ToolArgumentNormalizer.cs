using System.Collections;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace OpenDeepWiki.Agents;

/// <summary>
/// Normalizes LLM-produced tool call arguments against an <see cref="AIFunction"/>'s JSON schema
/// before invocation. Local models (e.g. via LM Studio) frequently emit valid JSON with slightly
/// mismatched types—such as passing a JSON array <c>["**/*.sql", "**/*.py"]</c> for a
/// <c>string</c> parameter, or quoting numbers/booleans as strings (<c>"50"</c>, <c>"false"</c>).
/// Without coercion, <see cref="AIFunction.InvokeAsync"/> throws <see cref="JsonException"/>.
/// </summary>
public static class ToolArgumentNormalizer
{
    private static readonly Serilog.ILogger Logger =
        Serilog.Log.ForContext("SourceContext", typeof(ToolArgumentNormalizer).FullName!);

    private sealed record ParameterSchemaInfo(string CanonicalName, HashSet<string> Types, bool AllowsNull);

    /// <summary>
    /// Returns a dictionary of arguments coerced to match the parameter types declared in
    /// <paramref name="func"/>.<see cref="AIFunction.JsonSchema"/>. Returns the original
    /// dictionary unchanged if no coercion is needed.
    /// </summary>
    public static IDictionary<string, object?>? Normalize(
        AIFunction func,
        IDictionary<string, object?>? arguments)
    {
        if (arguments == null || arguments.Count == 0)
        {
            return arguments;
        }

        var schemaProps = ExtractSchemaProperties(func.JsonSchema);
        if (schemaProps.Count == 0)
        {
            return arguments;
        }

        Dictionary<string, object?>? normalized = null;
        List<string>? coercedKeys = null;

        foreach (var (key, value) in arguments)
        {
            if (!schemaProps.TryGetValue(key, out var paramInfo))
            {
                normalized?.Add(key, value);
                continue;
            }

            var targetKey = !string.Equals(key, paramInfo.CanonicalName, StringComparison.Ordinal) &&
                            !arguments.ContainsKey(paramInfo.CanonicalName)
                ? paramInfo.CanonicalName
                : key;

            var coercedValue = CoerceValue(value, paramInfo, out var valueChanged);
            var keyChanged = !string.Equals(targetKey, key, StringComparison.Ordinal);

            if (valueChanged || keyChanged)
            {
                if (normalized == null)
                {
                    normalized = new Dictionary<string, object?>(arguments.Count, StringComparer.OrdinalIgnoreCase);
                    foreach (var (prevKey, prevVal) in arguments)
                    {
                        if (string.Equals(prevKey, key, StringComparison.Ordinal))
                        {
                            break;
                        }
                        normalized[prevKey] = prevVal;
                    }
                }

                normalized[targetKey] = coercedValue;
                coercedKeys ??= new List<string>();
                coercedKeys.Add(targetKey);
            }
            else if (normalized != null)
            {
                normalized[targetKey] = value;
            }
        }

        if (coercedKeys is { Count: > 0 })
        {
            Logger.Debug(
                "Normalized tool arguments for {ToolName}: coerced [{CoercedKeys}] to match JSON schema.",
                func.Name,
                string.Join(", ", coercedKeys));
        }

        return normalized ?? arguments;
    }

    private static Dictionary<string, ParameterSchemaInfo> ExtractSchemaProperties(JsonElement schema)
    {
        var result = new Dictionary<string, ParameterSchemaInfo>(StringComparer.OrdinalIgnoreCase);
        if (schema.ValueKind != JsonValueKind.Object ||
            !schema.TryGetProperty("properties", out var props) ||
            props.ValueKind != JsonValueKind.Object)
        {
            return result;
        }

        foreach (var prop in props.EnumerateObject())
        {
            var types = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var allowsNull = false;
            CollectSchemaTypes(prop.Value, types, ref allowsNull);

            if (types.Count > 0)
            {
                result[prop.Name] = new ParameterSchemaInfo(prop.Name, types, allowsNull);
            }
        }

        return result;
    }

    private static void CollectSchemaTypes(JsonElement propSchema, HashSet<string> types, ref bool allowsNull)
    {
        if (propSchema.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (propSchema.TryGetProperty("type", out var typeElem))
        {
            if (typeElem.ValueKind == JsonValueKind.String)
            {
                var t = typeElem.GetString();
                if (string.Equals(t, "null", StringComparison.OrdinalIgnoreCase))
                {
                    allowsNull = true;
                }
                else if (!string.IsNullOrEmpty(t))
                {
                    types.Add(t);
                }
            }
            else if (typeElem.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in typeElem.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String)
                    {
                        continue;
                    }

                    var t = item.GetString();
                    if (string.Equals(t, "null", StringComparison.OrdinalIgnoreCase))
                    {
                        allowsNull = true;
                    }
                    else if (!string.IsNullOrEmpty(t))
                    {
                        types.Add(t);
                    }
                }
            }
        }

        foreach (var combiner in new[] { "anyOf", "oneOf" })
        {
            if (propSchema.TryGetProperty(combiner, out var branches) &&
                branches.ValueKind == JsonValueKind.Array)
            {
                foreach (var branch in branches.EnumerateArray())
                {
                    CollectSchemaTypes(branch, types, ref allowsNull);
                }
            }
        }
    }

    private static object? CoerceValue(object? value, ParameterSchemaInfo schema, out bool changed)
    {
        changed = false;
        if (value == null)
        {
            return null;
        }

        // Only coerce when the schema has a single unambiguous non-null type
        if (schema.Types.Count != 1)
        {
            return value;
        }

        var expectedType = schema.Types.First();

        return expectedType.ToLowerInvariant() switch
        {
            "string" => CoerceToString(value, schema.AllowsNull, out changed),
            "integer" => CoerceToInteger(value, out changed),
            "number" => CoerceToNumber(value, out changed),
            "boolean" => CoerceToBoolean(value, out changed),
            "array" => CoerceToArray(value, out changed),
            _ => value
        };
    }

    private static object? CoerceToString(object value, bool allowsNull, out bool changed)
    {
        changed = false;

        if (value is string)
        {
            return value;
        }

        if (value is JsonElement je)
        {
            switch (je.ValueKind)
            {
                case JsonValueKind.String:
                    return value;

                case JsonValueKind.Null:
                case JsonValueKind.Undefined:
                    return value;

                case JsonValueKind.Array:
                    changed = true;
                    return CoerceJsonArrayToStringElement(je, allowsNull);

                case JsonValueKind.Number:
                case JsonValueKind.True:
                case JsonValueKind.False:
                case JsonValueKind.Object:
                    changed = true;
                    return JsonSerializer.SerializeToElement(je.GetRawText());

                default:
                    return value;
            }
        }

        if (value is IEnumerable enumerable)
        {
            var items = new List<string>();
            foreach (var item in enumerable)
            {
                if (item == null)
                {
                    continue;
                }

                var s = item is JsonElement itemJe
                    ? (itemJe.ValueKind == JsonValueKind.String ? itemJe.GetString() : itemJe.GetRawText())
                    : Convert.ToString(item, CultureInfo.InvariantCulture);

                if (!string.IsNullOrWhiteSpace(s))
                {
                    items.Add(s);
                }
            }

            changed = true;
            if (items.Count == 0)
            {
                return allowsNull ? null : JsonSerializer.SerializeToElement(string.Empty);
            }

            return JsonSerializer.SerializeToElement(items.Count == 1 ? items[0] : string.Join(",", items));
        }

        changed = true;
        return JsonSerializer.SerializeToElement(Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty);
    }

    private static object? CoerceJsonArrayToStringElement(JsonElement array, bool allowsNull)
    {
        var length = array.GetArrayLength();
        if (length == 0)
        {
            return allowsNull ? null : JsonSerializer.SerializeToElement(string.Empty);
        }

        var parts = new List<string>(length);
        foreach (var item in array.EnumerateArray())
        {
            switch (item.ValueKind)
            {
                case JsonValueKind.String:
                    var s = item.GetString();
                    if (!string.IsNullOrWhiteSpace(s))
                    {
                        parts.Add(s);
                    }
                    break;

                case JsonValueKind.Number:
                case JsonValueKind.True:
                case JsonValueKind.False:
                    parts.Add(item.GetRawText());
                    break;

                case JsonValueKind.Null:
                case JsonValueKind.Undefined:
                    break;

                default:
                    // Contains nested object/array — preserve as raw JSON text
                    return JsonSerializer.SerializeToElement(array.GetRawText());
            }
        }

        if (parts.Count == 0)
        {
            return allowsNull ? null : JsonSerializer.SerializeToElement(string.Empty);
        }

        var joined = parts.Count == 1 ? parts[0] : string.Join(",", parts);
        return JsonSerializer.SerializeToElement(joined);
    }

    private static object? CoerceToInteger(object value, out bool changed)
    {
        changed = false;

        if (value is JsonElement je)
        {
            if (je.ValueKind == JsonValueKind.Array && je.GetArrayLength() == 1)
            {
                var inner = CoerceToInteger(je[0], out _);
                changed = true;
                return inner;
            }

            if (je.ValueKind == JsonValueKind.String && TryParseIntegerString(je.GetString(), out var parsed))
            {
                changed = true;
                return JsonSerializer.SerializeToElement(parsed);
            }

            return value;
        }

        if (value is string s && TryParseIntegerString(s, out var parsedStr))
        {
            changed = true;
            return JsonSerializer.SerializeToElement(parsedStr);
        }

        return value;
    }

    private static object? CoerceToNumber(object value, out bool changed)
    {
        changed = false;

        if (value is JsonElement je)
        {
            if (je.ValueKind == JsonValueKind.Array && je.GetArrayLength() == 1)
            {
                var inner = CoerceToNumber(je[0], out _);
                changed = true;
                return inner;
            }

            if (je.ValueKind == JsonValueKind.String &&
                double.TryParse(je.GetString()?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                changed = true;
                return JsonSerializer.SerializeToElement(parsed);
            }

            return value;
        }

        if (value is string s &&
            double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedStr))
        {
            changed = true;
            return JsonSerializer.SerializeToElement(parsedStr);
        }

        return value;
    }

    private static object? CoerceToBoolean(object value, out bool changed)
    {
        changed = false;

        if (value is JsonElement je)
        {
            if (je.ValueKind == JsonValueKind.Array && je.GetArrayLength() == 1)
            {
                var inner = CoerceToBoolean(je[0], out _);
                changed = true;
                return inner;
            }

            if (je.ValueKind == JsonValueKind.String && TryParseBooleanString(je.GetString(), out var parsed))
            {
                changed = true;
                return JsonSerializer.SerializeToElement(parsed);
            }

            if (je.ValueKind == JsonValueKind.Number && je.TryGetInt64(out var num))
            {
                changed = true;
                return JsonSerializer.SerializeToElement(num != 0);
            }

            return value;
        }

        if (value is string s && TryParseBooleanString(s, out var parsedStr))
        {
            changed = true;
            return JsonSerializer.SerializeToElement(parsedStr);
        }

        return value;
    }

    private static object? CoerceToArray(object value, out bool changed)
    {
        changed = false;

        if (value is JsonElement je &&
            je.ValueKind != JsonValueKind.Array &&
            je.ValueKind != JsonValueKind.Null &&
            je.ValueKind != JsonValueKind.Undefined)
        {
            changed = true;
            return JsonSerializer.SerializeToElement(new[] { je });
        }

        return value;
    }

    private static bool TryParseIntegerString(string? input, out long value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        var trimmed = input.Trim();
        if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }

        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) &&
            double.IsFinite(d) &&
            Math.Truncate(d) == d &&
            d >= long.MinValue &&
            d <= long.MaxValue)
        {
            value = (long)d;
            return true;
        }

        return false;
    }

    private static bool TryParseBooleanString(string? input, out bool value)
    {
        value = false;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        switch (input.Trim().ToLowerInvariant())
        {
            case "true":
            case "1":
            case "yes":
                value = true;
                return true;

            case "false":
            case "0":
            case "no":
                value = false;
                return true;

            default:
                return false;
        }
    }
}
