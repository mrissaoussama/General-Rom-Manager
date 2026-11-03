using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace RomManagerShared.Base.Library;

/// <summary>Serializes roms of any concrete type, keeping the runtime type.</summary>
public static class RomSnapshot
{
    private sealed record Entry(string Type, JsonElement Data);

    private static readonly JsonSerializerOptions Options = new()
    {
        ReferenceHandler = ReferenceHandler.IgnoreCycles,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { IncludeNonPublicSetters } },
    };

    public static string Serialize(IEnumerable<Rom> roms)
    {
        var entries = roms.Select(rom => new Entry(
            $"{rom.GetType().FullName}, {rom.GetType().Assembly.GetName().Name}",
            JsonSerializer.SerializeToElement(rom, rom.GetType(), Options)));
        return JsonSerializer.Serialize(entries, Options);
    }

    public static List<Rom> Deserialize(string json)
    {
        var entries = JsonSerializer.Deserialize<List<Entry>>(json, Options) ?? [];
        var roms = new List<Rom>(entries.Count);
        foreach (var entry in entries)
        {
            // By full name among loaded modules: rows written before a type moved assemblies still resolve, and a
            // console whose module was removed reads as plain roms instead of failing.
            var type = ConsoleModules.FindType(entry.Type.Split(',')[0].Trim());
            if (type is null || !typeof(Rom).IsAssignableFrom(type))
                type = typeof(Rom);
            if (entry.Data.Deserialize(type, Options) is Rom rom)
                roms.Add(rom);
        }
        return roms;
    }

    /// <summary>
    /// Like <see cref="Deserialize"/>, but a row that no longer reads (corrupt, or written by a build whose types
    /// changed incompatibly) returns false with the reason instead of throwing.
    /// </summary>
    public static bool TryDeserialize(string json, out List<Rom> roms, out string? error)
    {
        try
        {
            roms = Deserialize(json);
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException
                                       or ArgumentException or InvalidCastException or TargetInvocationException)
        {
            roms = [];
            error = ex.Message;
            return false;
        }
    }

    // Several rom properties use internal/private setters. Compiled once per property (the options cache the type
    // info), instead of a reflection call per row.
    private static void IncludeNonPublicSetters(JsonTypeInfo typeInfo)
    {
        if (typeInfo.Kind != JsonTypeInfoKind.Object) return;
        foreach (var property in typeInfo.Properties)
        {
            if (property.Set is not null || property.AttributeProvider is not PropertyInfo info) continue;
            var setter = info.GetSetMethod(nonPublic: true);
            if (setter is not null && !setter.IsStatic)
                property.Set = CompileSetter(setter, info.PropertyType);
        }
    }

    private static Action<object, object?> CompileSetter(MethodInfo setter, Type valueType)
    {
        var target = Expression.Parameter(typeof(object), "target");
        var value = Expression.Parameter(typeof(object), "value");
        var call = Expression.Call(Expression.Convert(target, setter.DeclaringType!), setter, Expression.Convert(value, valueType));
        return Expression.Lambda<Action<object, object?>>(call, target, value).Compile();
    }
}
