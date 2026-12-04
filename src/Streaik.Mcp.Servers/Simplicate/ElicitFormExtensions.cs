
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModelContextProtocol.Protocol;

namespace Streaik.Mcp.Servers.Simplicate;

internal static class ElicitFormExtensions
{
    public static string GetJsonPropertyName(this PropertyInfo prop) =>
           prop.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? prop.Name;

    public static string? GetDescription(this PropertyInfo prop) =>
        prop.GetCustomAttribute<DescriptionAttribute>()?.Description;

    public static object? GetDefaultValue(this PropertyInfo prop) =>
        prop.GetCustomAttribute<DefaultValueAttribute>()?.Value;

    public static bool IsEmail(this PropertyInfo prop) =>
        prop.GetCustomAttribute<EmailAddressAttribute>() != null;

    public static List<string> GetRequiredProperties(Type type)
        => [.. type
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => Attribute.IsDefined(p, typeof(RequiredAttribute)))
            .Select(p =>
            {
                var jsonAttr = p.GetCustomAttribute<JsonPropertyNameAttribute>();
                return jsonAttr?.Name ?? p.Name;
            })];

    public static string GetElicitDescription<T>(string? message = null)
    {
        var type = typeof(T);
        var descAttr = type.GetCustomAttribute<DescriptionAttribute>();
        string description;

        if (!string.IsNullOrEmpty(descAttr?.Description))
        {
            // Only use string.Format if message is not null/empty
            if (!string.IsNullOrEmpty(message))
                description = string.Format(descAttr.Description, $"<b>{message}</b>");
            else
                description = descAttr.Description;
        }
        else
        {
            description = $"Please fill in the details for {type.Name}";
        }

        return description;
    }

    public static ElicitRequestParams CreateElicitRequestParamsForType<T>(T defaultValues, string? message = null)
        => CreateElicitRequestParamsForType(defaultValues, propertyOverrides: null, message);

    public static ElicitRequestParams CreateElicitRequestParamsForType<T>(
        T defaultValues,
        IReadOnlyDictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>? propertyOverrides,
        string? message = null)
    {
        var type = typeof(T);
        var description = GetElicitDescription<T>(message);

        var properties = typeof(T)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .ToDictionary(
                prop => prop.GetJsonPropertyName(),
                prop =>
                {
                    if (propertyOverrides?.TryGetValue(prop.GetJsonPropertyName(), out var schema) == true)
                        return schema;
                    object? defVal = defaultValues == null
                        ? null
                        : prop.GetValue(defaultValues);

                    return prop.ToElicitSchemaDef(defVal);
                });

        if (propertyOverrides != null)
        {
            foreach (var propertyOverride in propertyOverrides)
            {
                properties[propertyOverride.Key] = propertyOverride.Value;
            }
        }

        var required = GetRequiredProperties(type);

        return new ElicitRequestParams
        {
            Message = description,
            // ElicitationId = Guid.NewGuid().ToString(),
            RequestedSchema = new ElicitRequestParams.RequestSchema
            {
                Properties = properties,
                Required = required
            }
        };
    }

    public static (double? min, double? max) GetRange(this PropertyInfo prop)
    {
        var rangeAttr = prop.GetCustomAttribute<RangeAttribute>();
        if (rangeAttr != null)
        {
            // These can be double, int, etc.
            double? min = rangeAttr.Minimum as double? ?? Convert.ToDouble(rangeAttr.Minimum);
            double? max = rangeAttr.Maximum as double? ?? Convert.ToDouble(rangeAttr.Maximum);
            return (min, max);
        }
        return (null, null);
    }

    public static int? GetMinLength(this PropertyInfo prop) =>
        prop.GetCustomAttribute<MinLengthAttribute>()?.Length;

    public static int? GetMaxLength(this PropertyInfo prop) =>
        prop.GetCustomAttribute<MaxLengthAttribute>()?.Length;

    public static ElicitRequestParams.PrimitiveSchemaDefinition ToElicitSchemaDef(this PropertyInfo prop, dynamic? defaultValue = null)
    {
        var title = prop.Name;
        var desc = prop.GetDescription();
        var type = prop.PropertyType;

        // Enum detection (works for nullable enums too)
        var enumType = Nullable.GetUnderlyingType(type) ?? (type.IsEnum ? type : null);

        if (enumType != null && enumType.IsEnum)
        {
            var enumFields = enumType.GetFields(BindingFlags.Public | BindingFlags.Static);
            var enumOptions = enumFields
                .Select(field => new ElicitRequestParams.EnumSchemaOption
                {
                    Title = field.GetCustomAttribute<DisplayAttribute>()?.Name ?? field.Name,
                    Const = field.GetCustomAttribute<EnumMemberAttribute>()?.Value ?? field.Name,
                })
                .ToArray();

            // Map default enum value -> its EnumMember const string
            string? defaultConst = null;

            if (defaultValue != null)
            {
                // if someone already passed a string, keep it
                if (defaultValue is string s)
                {
                    defaultConst = s;
                }
                else
                {
                    var enumName = Enum.GetName(enumType, defaultValue);
                    if (enumName != null)
                    {
                        var field = enumType.GetField(enumName);
                        if (field != null)
                        {
                            var enumMemberAttr = (EnumMemberAttribute?)Attribute.GetCustomAttribute(field, typeof(EnumMemberAttribute));
                            defaultConst = enumMemberAttr?.Value ?? enumName;
                        }
                    }
                }
            }

            // Only set enumNames if they differ from enum values
            return new ElicitRequestParams.TitledSingleSelectEnumSchema
            {
                Title = title,
                Description = desc,
                Default = defaultConst,
                OneOf = enumOptions,
            };
        }

        // Use switch for type logic (add more cases as needed)
        return type switch
        {
            Type t when t == typeof(string) => new ElicitRequestParams.StringSchema
            {
                Title = title,
                Format = prop.IsEmail() ? "email" : null,
                Description = desc,
                Default = defaultValue,
                MinLength = prop.GetMinLength(),
                MaxLength = prop.GetMaxLength()
            },
            Type t when t == typeof(int) || t == typeof(int?) ||
                        t == typeof(decimal) || t == typeof(decimal?) ||
                        t == typeof(double) || t == typeof(double?) =>
            new ElicitRequestParams.NumberSchema
            {
                Title = title,
                Description = desc,
                // The protocol schema uses double?, while DTO defaults can be decimal.
                Default = defaultValue is null
                    ? (double?)null
                    : Convert.ToDouble((object)defaultValue, System.Globalization.CultureInfo.InvariantCulture),
                Minimum = prop.GetRange().min,
                Maximum = prop.GetRange().max
            },
            Type t when t == typeof(Uri) => new ElicitRequestParams.StringSchema
            {
                Title = title,
                Format = "uri",
                Default = defaultValue?.ToString(),
                Description = desc
            },
            Type t when
            t == typeof(DateTime) ||
            t == typeof(DateTime?) ||
            t == typeof(DateTimeOffset) ||
            t == typeof(DateTimeOffset?)
            => new ElicitRequestParams.StringSchema
            {
                Title = title,
                Format = "date-time",
                Default = defaultValue switch
                {
                    DateTime dt =>
                        DateTime.SpecifyKind(dt, DateTimeKind.Utc).ToString("O"),

                    DateTimeOffset dto =>
                        dto.ToString("O"),

                    _ => defaultValue
                },
                Description = desc
            },
            Type t when t == typeof(bool) || t == typeof(bool?) => new ElicitRequestParams.BooleanSchema
            {
                Title = title,
                Description = desc,
                Default = defaultValue,
                //   Default = prop.GetDefaultValue() as bool?
            },
            _ => new ElicitRequestParams.StringSchema
            {
                Title = title,
                Default = defaultValue is null ? null : JsonSerializer.Serialize((object)defaultValue),
                Description = $"{desc} Enter JSON for this field."
            }
        };
    }

}
