using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Pegasus.IntegrationTests;

/// <summary>
/// A tool answer with every nullable value null and one entry in every list,
/// and the part of JSON Schema the MCP output schemas use to check it.
/// </summary>
internal static class McpNullAnswer
{
    private const int MaximumDepth = 12;

    /// <summary>
    /// No constructor runs: an answer is a shape here, not a fact, and a
    /// constructor may refuse the placeholder values.
    /// </summary>
    public static object Of(Type type) => Of(type, type.Name, 0);

    private static object Of(Type type, string path, int depth)
    {
        if (type == typeof(string))
        {
            return "x";
        }
        if (type == typeof(JsonElement))
        {
            return JsonSerializer.SerializeToElement("x");
        }
        if (type.IsEnum)
        {
            return Enum.GetValues(type).GetValue(0)!;
        }
        if (type.Namespace == "System" && type.IsValueType)
        {
            return RuntimeHelpers.GetUninitializedObject(type);
        }

        var entry = type.IsArray
            ? type.GetElementType()
            : type.IsGenericType && type.IsAssignableFrom(type.GetGenericArguments()[0].MakeArrayType())
                ? type.GetGenericArguments()[0]
                : null;
        if (entry is not null)
        {
            var list = Array.CreateInstance(entry, depth < MaximumDepth / 2 ? 1 : 0);
            if (list.Length == 1 && Nullable.GetUnderlyingType(entry) is null)
            {
                list.SetValue(Of(entry, path + "[0]", depth + 1), 0);
            }
            return list;
        }
        if (type.IsGenericType && type.GetGenericArguments().Length == 1)
        {
            var set = typeof(HashSet<>).MakeGenericType(type.GetGenericArguments());
            if (type.IsAssignableFrom(set))
            {
                return Activator.CreateInstance(set)!;
            }
        }
        if (type.IsGenericType && type.GetGenericArguments().Length == 2)
        {
            var dictionary = typeof(Dictionary<,>).MakeGenericType(type.GetGenericArguments());
            if (type.IsAssignableFrom(dictionary))
            {
                return Activator.CreateInstance(dictionary)!;
            }
        }

        Assert.True(depth < MaximumDepth, $"{path}: {type} nests too deeply to sample.");
        Assert.False(type.IsAbstract || type.ContainsGenericParameters, $"{path}: {type} cannot be sampled.");
        var answer = RuntimeHelpers.GetUninitializedObject(type);
        var nullability = new NullabilityInfoContext();
        for (var level = type; level is not null && level != typeof(object); level = level.BaseType)
        {
            foreach (var property in level.GetProperties(
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                var field = level.GetField(
                    $"<{property.Name}>k__BackingField", BindingFlags.NonPublic | BindingFlags.Instance);
                if (field is not null
                    && nullability.Create(property).ReadState != NullabilityState.Nullable)
                {
                    field.SetValue(answer, Of(property.PropertyType, $"{path}.{property.Name}", depth + 1));
                }
            }
        }
        return answer;
    }

    /// <summary>Where the value does not fit the schema, one line each.</summary>
    public static List<string> Failures(JsonElement root, JsonElement schema, JsonElement value, string path)
    {
        if (schema.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        var failures = new List<string>();
        if (schema.TryGetProperty("$ref", out var reference))
        {
            var target = root;
            foreach (var step in reference.GetString()!.Split('/').Skip(1))
            {
                var name = step.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
                target = target.ValueKind == JsonValueKind.Array
                    ? target.EnumerateArray().ElementAt(int.Parse(name, System.Globalization.CultureInfo.InvariantCulture))
                    : target.GetProperty(name);
            }
            failures.AddRange(Failures(root, target, value, path));
        }
        if (schema.TryGetProperty("type", out var type)
            && !(type.ValueKind == JsonValueKind.Array
                ? type.EnumerateArray().Any(one => IsOfType(value, one.GetString()!))
                : IsOfType(value, type.GetString()!)))
        {
            failures.Add($"{path} is {value.ValueKind}, not {type}");
        }
        if (schema.TryGetProperty("enum", out var values)
            && !values.EnumerateArray().Any(one => JsonElement.DeepEquals(one, value)))
        {
            failures.Add($"{path} is {value}, not one of {values}");
        }
        if (schema.TryGetProperty("anyOf", out var choices)
            && !choices.EnumerateArray().Any(choice => Failures(root, choice, value, path).Count == 0))
        {
            failures.Add($"{path} fits none of its schema's choices");
        }
        if (value.ValueKind == JsonValueKind.Object)
        {
            if (schema.TryGetProperty("required", out var required))
            {
                failures.AddRange(required.EnumerateArray()
                    .Where(name => !value.TryGetProperty(name.GetString()!, out _))
                    .Select(name => $"{path} lacks the required {name}"));
            }
            if (schema.TryGetProperty("properties", out var properties))
            {
                foreach (var property in properties.EnumerateObject())
                {
                    if (value.TryGetProperty(property.Name, out var inner))
                    {
                        failures.AddRange(Failures(root, property.Value, inner, $"{path}.{property.Name}"));
                    }
                }
            }
        }
        if (value.ValueKind == JsonValueKind.Array && schema.TryGetProperty("items", out var items))
        {
            foreach (var entry in value.EnumerateArray())
            {
                failures.AddRange(Failures(root, items, entry, $"{path}[]"));
            }
        }
        return failures;
    }

    private static bool IsOfType(JsonElement value, string type) => type switch
    {
        "null" => value.ValueKind == JsonValueKind.Null,
        "object" => value.ValueKind == JsonValueKind.Object,
        "array" => value.ValueKind == JsonValueKind.Array,
        "string" => value.ValueKind == JsonValueKind.String,
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        _ => value.ValueKind == JsonValueKind.Number
    };
}
