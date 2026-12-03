using System.ComponentModel.DataAnnotations;
using System.Text;
using System.Text.RegularExpressions;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static class SkillDocumentParser
{
    public static ParsedSkillDocument Parse(string text, string expectedDirectoryName)
    {
        var result = new ParsedSkillDocument();
        if (string.IsNullOrWhiteSpace(text))
        {
            result.Errors.Add("SKILL.md is empty.");
            return result;
        }

        var normalized = text.Replace("\r\n", "\n");
        var lines = normalized.Split('\n');
        var bodyStart = 0;
        var frontmatter = new List<string>();

        if (lines.Length > 0 && lines[0].Trim() == "---")
        {
            var closed = false;
            for (var i = 1; i < lines.Length; i++)
            {
                if (lines[i].Trim() == "---")
                {
                    bodyStart = i + 1;
                    closed = true;
                    break;
                }

                frontmatter.Add(lines[i]);
            }

            if (!closed)
                result.Errors.Add("SKILL.md frontmatter is missing a closing '---' line.");
        }
        else
        {
            result.Warnings.Add("SKILL.md does not start with YAML frontmatter. This is allowed for legacy reads but not for strict spec compliance.");
            result.Body = normalized.Trim();
            result.Errors.Add("SKILL.md must start with YAML frontmatter.");
            return result;
        }

        ParseFrontmatter(result, frontmatter);
        result.Body = string.Join("\n", lines.Skip(bodyStart)).Trim();

        if (string.IsNullOrWhiteSpace(result.Name))
            result.Errors.Add("Frontmatter must contain a non-empty name field.");
        else if (!string.Equals(result.Name, expectedDirectoryName, StringComparison.Ordinal))
            result.Errors.Add($"Frontmatter name '{result.Name}' must match the folder name '{expectedDirectoryName}'.");

        if (string.IsNullOrWhiteSpace(result.Description))
            result.Errors.Add("Frontmatter must contain a non-empty description field.");

        if (!string.IsNullOrWhiteSpace(result.Name))
        {
            if (result.Name.Length > 64)
                result.Errors.Add("name must be 64 characters or less.");
            if (!Regex.IsMatch(result.Name, "^[a-z0-9]+(?:-[a-z0-9]+)*$"))
                result.Errors.Add("name must contain only lowercase letters, numbers, and single hyphens.");
        }

        if (!string.IsNullOrWhiteSpace(result.Description) && result.Description.Length > 1024)
            result.Errors.Add("description must be 1024 characters or less.");

        if (!string.IsNullOrWhiteSpace(result.Compatibility) && result.Compatibility.Length > 500)
            result.Warnings.Add("compatibility exceeds the recommended 500 character limit.");

        return result;
    }

    public static string Render(OneDriveSkillsEditor.SkillWriteDefinition definition)
    {
        var sb = new StringBuilder();
        sb.AppendLine("---");
        sb.AppendLine($"name: {QuoteYaml(definition.Name)}");
        sb.AppendLine($"description: {QuoteYaml(definition.Description)}");

        if (!string.IsNullOrWhiteSpace(definition.License))
            sb.AppendLine($"license: {QuoteYaml(definition.License)}");
        if (!string.IsNullOrWhiteSpace(definition.Compatibility))
            sb.AppendLine($"compatibility: {QuoteYaml(definition.Compatibility)}");
        if (!string.IsNullOrWhiteSpace(definition.AllowedTools))
            sb.AppendLine($"allowed-tools: {QuoteYaml(definition.AllowedTools)}");

        if (definition.Metadata.Count > 0)
        {
            sb.AppendLine("metadata:");
            foreach (var item in definition.Metadata.OrderBy(a => a.Key, StringComparer.OrdinalIgnoreCase))
                sb.AppendLine($"  {item.Key}: {QuoteYaml(item.Value)}");
        }

        sb.AppendLine("---");
        sb.AppendLine();
        sb.Append(definition.Body.Replace("\r\n", "\n").Trim());
        sb.AppendLine();
        return sb.ToString();
    }

    public static Dictionary<string, string> ParseMetadataLines(string? metadata)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(metadata))
            return result;

        foreach (var rawLine in metadata.Replace("\r\n", "\n").Split('\n'))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(line))
                continue;

            var separator = line.IndexOf('=');
            if (separator <= 0)
                throw new ValidationException("metadata lines must use key=value format.");

            var key = line[..separator].Trim();
            var value = line[(separator + 1)..].Trim();
            if (string.IsNullOrWhiteSpace(key))
                throw new ValidationException("metadata keys cannot be empty.");

            result[key] = value;
        }

        return result;
    }

    public static string RenderMetadataLines(Dictionary<string, string> metadata)
        => string.Join("\n", metadata.OrderBy(a => a.Key, StringComparer.OrdinalIgnoreCase).Select(a => $"{a.Key}={a.Value}"));

    private static void ParseFrontmatter(ParsedSkillDocument result, List<string> lines)
    {
        var currentKey = string.Empty;
        foreach (var rawLine in lines)
        {
            var line = rawLine ?? string.Empty;
            if (string.IsNullOrWhiteSpace(line))
                continue;

            if (line.StartsWith("  ") && currentKey.Equals("metadata", StringComparison.OrdinalIgnoreCase))
            {
                var trimmed = line.Trim();
                var idx = trimmed.IndexOf(':');
                if (idx > 0)
                {
                    var key = trimmed[..idx].Trim();
                    var metadataValue = Unquote(trimmed[(idx + 1)..].Trim());
                    if (!string.IsNullOrWhiteSpace(key))
                        result.Metadata[key] = metadataValue;
                }

                continue;
            }

            var separator = line.IndexOf(':');
            if (separator <= 0)
                continue;

            var keyName = line[..separator].Trim();
            var value = Unquote(line[(separator + 1)..].Trim());
            currentKey = keyName;

            switch (keyName)
            {
                case "name":
                    result.Name = value;
                    break;
                case "description":
                    result.Description = value;
                    break;
                case "license":
                    result.License = value;
                    break;
                case "compatibility":
                    result.Compatibility = value;
                    break;
                case "allowed-tools":
                    result.AllowedTools = value;
                    break;
                case "metadata":
                    break;
                default:
                    result.Metadata[keyName] = value;
                    result.Warnings.Add($"Unrecognized frontmatter field '{keyName}' was preserved as metadata for compatibility.");
                    break;
            }
        }
    }

    private static string Unquote(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var trimmed = value.Trim();
        if ((trimmed.StartsWith('"') && trimmed.EndsWith('"')) || (trimmed.StartsWith('\'') && trimmed.EndsWith('\'')))
            return trimmed[1..^1];

        return trimmed;
    }

    private static string QuoteYaml(string value)
        => $"\"{value.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"";

    internal sealed class ParsedSkillDocument
    {
        public string? Name { get; set; }
        public string? Description { get; set; }
        public string? License { get; set; }
        public string? Compatibility { get; set; }
        public string? AllowedTools { get; set; }
        public Dictionary<string, string> Metadata { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public string Body { get; set; } = string.Empty;
        public List<string> Warnings { get; set; } = [];
        public List<string> Errors { get; set; } = [];
    }
}
