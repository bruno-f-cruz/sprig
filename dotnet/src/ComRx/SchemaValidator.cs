using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace ComRx
{
    /// <summary>
    /// Checks values against the manifest's type schemas: the JSON Schema subset the spec format allows (types,
    /// required, enum, $ref, oneOf, items, additionalProperties, min/max, exclusive min/max, lengths, pattern,
    /// item counts, formats byte and date-time). The spec loader refuses anything else, so this is complete for
    /// every valid spec. Servers use it to answer invalid requests with invalid_params.
    /// </summary>
    public sealed class SchemaValidator
    {
        readonly JObject defs;
        readonly Dictionary<string, Regex> patterns = new Dictionary<string, Regex>();

        public SchemaValidator(JObject defs)
        {
            this.defs = defs ?? new JObject();
        }

        /// <summary>Problems with <paramref name="value"/> as an instance of type <paramref name="typeName"/>; empty when valid.</summary>
        public IReadOnlyList<string> Validate(JToken value, string typeName)
        {
            var errors = new List<string>();
            var schema = defs[typeName] as JObject;
            if (schema == null) errors.Add($"<root>: no type '{typeName}'");
            else Check(value ?? JValue.CreateNull(), schema, "<root>", errors);
            return errors;
        }

        void Check(JToken value, JObject schema, string path, List<string> errors)
        {
            if (schema.TryGetValue("$ref", out var reference))
            {
                var target = defs[((string)reference).Replace("#/$defs/", "")] as JObject;
                if (target != null) Check(value, target, path, errors);
            }
            if (schema.TryGetValue("oneOf", out var oneOf))
            {
                var matches = oneOf.OfType<JObject>().Count(option => { var e = new List<string>(); Check(value, option, path, e); return e.Count == 0; });
                if (matches != 1) errors.Add($"{path}: must match exactly one of {oneOf.Count()} schemas (matches {matches})");
            }
            if (schema.TryGetValue("type", out var type))
            {
                var kinds = type.Type == JTokenType.Array ? type.Select(k => (string)k).ToArray() : new[] { (string)type };
                if (!kinds.Any(k => IsKind(value, k)))
                {
                    errors.Add($"{path}: expected {string.Join(" or ", kinds)}, got {Describe(value)}");
                    return;
                }
            }
            if (schema.TryGetValue("enum", out var options) && !options.Any(o => JToken.DeepEquals(o, value)))
                errors.Add($"{path}: {value.ToString(Newtonsoft.Json.Formatting.None)} is not one of {options.ToString(Newtonsoft.Json.Formatting.None)}");

            switch (value.Type)
            {
                case JTokenType.Integer:
                case JTokenType.Float:
                    CheckNumber(value.Value<double>(), schema, path, errors);
                    break;
                case JTokenType.String:
                    CheckString((string)value, schema, path, errors);
                    break;
                case JTokenType.Array:
                    CheckArray((JArray)value, schema, path, errors);
                    break;
                case JTokenType.Object:
                    CheckObject((JObject)value, schema, path, errors);
                    break;
            }
        }

        static void CheckNumber(double number, JObject schema, string path, List<string> errors)
        {
            Bound(schema, "minimum", path, errors, limit => number >= limit, "at least");
            Bound(schema, "maximum", path, errors, limit => number <= limit, "at most");
            Bound(schema, "exclusiveMinimum", path, errors, limit => number > limit, "greater than");
            Bound(schema, "exclusiveMaximum", path, errors, limit => number < limit, "less than");

            void Bound(JObject s, string key, string p, List<string> e, Func<double, bool> ok, string words)
            {
                if (s.TryGetValue(key, out var limit) && !ok(limit.Value<double>()))
                    e.Add($"{p}: {number.ToString(CultureInfo.InvariantCulture)} must be {words} {limit}");
            }
        }

        void CheckString(string text, JObject schema, string path, List<string> errors)
        {
            if (schema.TryGetValue("minLength", out var min) && text.Length < (int)min) errors.Add($"{path}: shorter than {min} characters");
            if (schema.TryGetValue("maxLength", out var max) && text.Length > (int)max) errors.Add($"{path}: longer than {max} characters");
            if (schema.TryGetValue("pattern", out var pattern))
            {
                var source = (string)pattern;
                if (!patterns.TryGetValue(source, out var regex)) patterns[source] = regex = new Regex(source, RegexOptions.CultureInvariant);
                if (!regex.IsMatch(text)) errors.Add($"{path}: does not match {source}");
            }
            if (schema.TryGetValue("format", out var format))
            {
                if ((string)format == "byte" && !IsBase64(text)) errors.Add($"{path}: not base64");
                if ((string)format == "date-time" && !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                    errors.Add($"{path}: not a date-time");
            }
        }

        void CheckArray(JArray items, JObject schema, string path, List<string> errors)
        {
            if (schema.TryGetValue("minItems", out var min) && items.Count < (int)min) errors.Add($"{path}: fewer than {min} items");
            if (schema.TryGetValue("maxItems", out var max) && items.Count > (int)max) errors.Add($"{path}: more than {max} items");
            if (schema["items"] is JObject itemSchema)
                for (var i = 0; i < items.Count; i++) Check(items[i], itemSchema, $"{path}[{i}]", errors);
        }

        void CheckObject(JObject value, JObject schema, string path, List<string> errors)
        {
            var properties = schema["properties"] as JObject;
            if (schema["required"] is JArray required)
                foreach (var name in required.Select(r => (string)r))
                    if (value[name] == null) errors.Add($"{Join(path, name)}: required");
            foreach (var property in value.Properties())
            {
                if (properties?[property.Name] is JObject propertySchema)
                    Check(property.Value, propertySchema, Join(path, property.Name), errors);
                else if (schema["additionalProperties"] is JObject extra)
                    Check(property.Value, extra, Join(path, property.Name), errors);
            }
        }

        static string Join(string path, string name) => path == "<root>" ? name : $"{path}.{name}";

        static bool IsKind(JToken value, string kind)
        {
            switch (kind)
            {
                case "object": return value.Type == JTokenType.Object;
                case "array": return value.Type == JTokenType.Array;
                case "string": return value.Type == JTokenType.String;
                case "integer": return value.Type == JTokenType.Integer || (value.Type == JTokenType.Float && Math.Abs(value.Value<double>() % 1) == 0);
                case "number": return value.Type == JTokenType.Integer || value.Type == JTokenType.Float;
                case "boolean": return value.Type == JTokenType.Boolean;
                case "null": return value.Type == JTokenType.Null;
                default: return false;
            }
        }

        static string Describe(JToken value) => value.Type == JTokenType.Null ? "null" : value.Type.ToString().ToLowerInvariant();

        static bool IsBase64(string text)
        {
            try { Convert.FromBase64String(text); return true; }
            catch (FormatException) { return false; }
        }
    }
}
