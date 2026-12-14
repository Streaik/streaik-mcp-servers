using System.ComponentModel;
using static Streaik.Mcp.Servers.MicrosoftGraph.GraphToolSupport;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

public static class OneDriveSkillsEditor
{
    private static Task<CallToolResult> WithSkillFiles(RequestContext<CallToolRequestParams> context, Func<OneDriveSkillFiles, Task<CallToolResult>> execute) =>
        WithExceptionCheck(() => execute(context.Services!.GetRequiredService<OneDriveSkillFiles>()));

    [Description("Create a new OneDrive skill. The skill name must follow the Agent Skills naming rules and match the folder name.")]
    public class OneDriveSkillCreateInput
    {
        [JsonPropertyName("name")]
        [Required]
        [Description("Skill name. Lowercase letters, numbers, and hyphens only. Must match the skill folder name.")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("description")]
        [Required]
        [Description("Describe what the skill does and when to use it. Required by the Agent Skills specification.")]
        public string Description { get; set; } = string.Empty;

        [JsonPropertyName("instructions")]
        [MaxLength(int.MaxValue)]
        [Description("Markdown instructions for the SKILL.md body.")]
        public string? Instructions { get; set; }

        [JsonPropertyName("license")]
        [Description("Optional license text or reference.")]
        public string? License { get; set; }

        [JsonPropertyName("compatibility")]
        [Description("Optional compatibility notes such as runtime or client requirements.")]
        public string? Compatibility { get; set; }

        [JsonPropertyName("allowedTools")]
        [Description("Optional allowed-tools field. Space-delimited list per the spec.")]
        public string? AllowedTools { get; set; }

        [JsonPropertyName("metadata")]
        [Description("Optional metadata lines in key=value format, one per line.")]
        public string? Metadata { get; set; }
    }

    [Description("Update the SKILL.md metadata and instructions for a OneDrive skill.")]
    public sealed class OneDriveSkillManifestInput : OneDriveSkillCreateInput
    {
    }

    [Description("Create or update a file within a OneDrive skill folder.")]
    public sealed class OneDriveSkillFileUpsertInput
    {
        [JsonPropertyName("relativePath")]
        [Required]
        [Description("Relative path inside the skill folder, for example references/REFERENCE.md or assets/template.json.")]
        public string RelativePath { get; set; } = string.Empty;

        [JsonPropertyName("content")]
        [Required]
        [MaxLength(int.MaxValue)]
        [Description("UTF-8 text content to write into the target file.")]
        public string Content { get; set; } = string.Empty;
    }

    [Description("Import a single file into an existing OneDrive skill folder from a direct URL.")]
    public sealed class OneDriveSkillImportInput
    {
        [JsonPropertyName("fileUrl")]
        [Required]
        [Description("Direct file URL to download and copy into the skill folder.")]
        public string FileUrl { get; set; } = string.Empty;

        [JsonPropertyName("relativePath")]
        [Required]
        [Description("Destination relative path inside the skill folder.")]
        public string RelativePath { get; set; } = string.Empty;
    }

    [Description("Delete a single file from a OneDrive skill folder. The SKILL.md manifest cannot be deleted with this tool.")]
    [McpServerTool(
        Title = "Delete OneDrive Skill File",
        Name = "onedrive_skills_editor_delete_file",
        ReadOnly = false,
        OpenWorld = false,
        Destructive = true)]
    public static async Task<CallToolResult> OneDriveSkillsEditor_DeleteFile(
        [Description("Name of the skill folder under /skills.")] string skillName,
        [Description("Relative path inside the skill folder.")] string relativePath,
        RequestContext<CallToolRequestParams> context,
        CancellationToken cancellationToken = default) =>
        await WithSkillFiles(context, async graph =>
    {
        var normalizedName = OneDriveSkillFiles.NormalizeSkillName(skillName);
        var normalizedPath = OneDriveSkillFiles.NormalizeRelativePath(relativePath);
        if (normalizedPath.Equals(OneDriveSkillFiles.SkillManifestName, StringComparison.OrdinalIgnoreCase))
            throw new ValidationException("Use the SKILL.md update tool instead of deleting the manifest.");

        var drive = await graph.GetDefaultDriveAsync(cancellationToken)
                   ?? throw new Exception("Could not resolve default OneDrive.");

        var path = $"/{OneDriveSkillFiles.RootFolderName}/{normalizedName}/{normalizedPath}";
        await graph.DeleteAsync(context, drive, path, normalizedPath, folder: false, cancellationToken);
        return Text($"Deleted '{normalizedPath}' from skill '{normalizedName}'.");
    });

    [Description("List files inside a OneDrive skill folder.")]
    [McpServerTool(
        Title = "List OneDrive Skill Files",
        Name = "onedrive_skills_editor_list_files",
        ReadOnly = true,
        OpenWorld = false,
        Destructive = false)]
    public static async Task<CallToolResult> OneDriveSkillsEditor_ListFiles(
        [Description("Name of the skill folder under /skills.")] string skillName,
        RequestContext<CallToolRequestParams> context,
        CancellationToken cancellationToken = default) =>
        await WithSkillFiles(context, async graph =>
        await context.WithStructuredContent(async () =>
        {
            var normalizedName = OneDriveSkillFiles.NormalizeSkillName(skillName);
            var drive = await graph.GetDefaultDriveAsync(cancellationToken)
                    ?? throw new Exception("Could not resolve default OneDrive.");

            var files = await graph.ListFilesRecursivelyIfExistsAsync(
                drive,
                $"/{OneDriveSkillFiles.RootFolderName}/{normalizedName}",
                cancellationToken);

            return new
            {
                skillName = normalizedName,
                files
            };
        }));

    [Description("Inspect and validate a OneDrive skill manifest against the Agent Skills specification.")]
    [McpServerTool(
        Title = "Inspect OneDrive Skill Manifest",
        Name = "onedrive_skills_editor_inspect",
        ReadOnly = true,
        OpenWorld = false,
        Destructive = false)]
    public static async Task<CallToolResult> OneDriveSkillsEditor_Inspect(
        [Description("Name of the skill folder under /skills.")] string skillName,
        RequestContext<CallToolRequestParams> context,
        CancellationToken cancellationToken = default) =>
        await WithSkillFiles(context, async graph =>
        await context.WithStructuredContent(async () =>
    {
        var normalizedName = OneDriveSkillFiles.NormalizeSkillName(skillName);
        var drive = await graph.GetDefaultDriveAsync(cancellationToken)
                   ?? throw new Exception("Could not resolve default OneDrive.");

        var manifestPath = $"/{OneDriveSkillFiles.RootFolderName}/{normalizedName}/{OneDriveSkillFiles.SkillManifestName}";
        var manifestText = await graph.ReadTextFileAsync(drive, manifestPath, cancellationToken)
                           ?? throw new ValidationException($"Skill '{normalizedName}' is missing SKILL.md.");

        var parsed = SkillDocumentParser.Parse(manifestText, normalizedName);

        return new SkillInspectionResult
        {
            SkillName = normalizedName,
            IsValid = parsed.Errors.Count == 0,
            Name = parsed.Name,
            Description = parsed.Description,
            License = parsed.License,
            Compatibility = parsed.Compatibility,
            AllowedTools = parsed.AllowedTools,
            Metadata = parsed.Metadata,
            Warnings = parsed.Warnings,
            Errors = parsed.Errors,
            Body = parsed.Body
        };
    }));

    [Description("Create a new spec-compliant skill under /skills in the user's OneDrive.")]
    [McpServerTool(
        Title = "Create OneDrive Skill",
        Name = "onedrive_skills_editor_create",
        ReadOnly = false,
        OpenWorld = false,
        Destructive = false)]
    public static async Task<CallToolResult> OneDriveSkillsEditor_Create(
        [Description("Skill name. Lowercase letters, numbers, and hyphens only.")] string? name,
        [Description("Skill description. Required by the Agent Skills specification.")] string? description,
        [Description("Optional markdown instructions body.")] string? instructions,
        [Description("Optional license field.")] string? license,
        [Description("Optional compatibility field.")] string? compatibility,
        [Description("Optional allowed-tools field.")] string? allowedTools,
        [Description("Optional metadata lines in key=value format.")] string? metadata,
        RequestContext<CallToolRequestParams> context,
        CancellationToken cancellationToken = default) =>
        await WithSkillFiles(context, async graph =>
        await context.WithStructuredContent(async () =>
    {
        var typed = context.Elicit(
            new OneDriveSkillCreateInput
            {
                Name = name ?? string.Empty,
                Description = description ?? string.Empty,
                Instructions = instructions,
                License = license,
                Compatibility = compatibility,
                AllowedTools = allowedTools,
                Metadata = metadata
            }, cancellationToken);

        var definition = BuildDefinition(typed);
        var drive = await graph.GetDefaultDriveAsync(cancellationToken)
                   ?? throw new Exception("Could not resolve default OneDrive.");

        var folderPath = $"/{OneDriveSkillFiles.RootFolderName}/{definition.Name}";
        var manifestPath = $"{folderPath}/{OneDriveSkillFiles.SkillManifestName}";

        if (await graph.ExistsAsync(drive, manifestPath, cancellationToken))
            throw new ValidationException($"Skill '{definition.Name}' already exists.");

        await graph.EnsureFolderExistsAsync(drive, folderPath, cancellationToken);
        var manifest = SkillDocumentParser.Render(definition);
        await graph.WriteTextFileAsync(drive, manifestPath, manifest, cancellationToken, createOnly: true);

        return new SkillMutationResult
        {
            Success = true,
            SkillName = definition.Name,
            Message = "Skill created successfully.",
            Files = [OneDriveSkillFiles.SkillManifestName],
            Warnings = definition.Warnings
        };
    }));

    [Description("Create or update a text file inside a OneDrive skill folder. Uses elicitation so the client can confirm the final path and content before writing.")]
    [McpServerTool(
        Title = "Upsert OneDrive Skill File",
        Name = "onedrive_skills_editor_upsert_file",
        ReadOnly = false,
        OpenWorld = false,
        Destructive = false)]
    public static async Task<CallToolResult> OneDriveSkillsEditor_UpsertFile(
        [Description("Name of the skill folder under /skills.")] string skillName,
        [Description("Relative path inside the skill folder.")] string? relativePath,
        [Description("File content to write.")] string? content,
        RequestContext<CallToolRequestParams> context,
        CancellationToken cancellationToken = default) =>
        await WithSkillFiles(context, async graph =>
    {
        var normalizedName = OneDriveSkillFiles.NormalizeSkillName(skillName);
        var typed = context.Elicit(
            new OneDriveSkillFileUpsertInput
            {
                RelativePath = relativePath ?? string.Empty,
                Content = content ?? string.Empty
            }, cancellationToken);

        var normalizedPath = OneDriveSkillFiles.NormalizeRelativePath(typed.RelativePath);
        var drive = await graph.GetDefaultDriveAsync(cancellationToken)
                   ?? throw new Exception("Could not resolve default OneDrive.");

        if (normalizedPath.Equals(OneDriveSkillFiles.SkillManifestName, StringComparison.OrdinalIgnoreCase))
        {
            var parsed = SkillDocumentParser.Parse(typed.Content, normalizedName);
            if (parsed.Errors.Count > 0)
                throw new ValidationException(string.Join(" ", parsed.Errors));
        }

        var folderPath = $"/{OneDriveSkillFiles.RootFolderName}/{normalizedName}";
        var targetPath = $"{folderPath}/{normalizedPath}";
        await graph.EnsureFolderExistsAsync(drive, targetPath[..targetPath.LastIndexOf('/')], cancellationToken);
        await graph.WriteTextFileAsync(drive, targetPath, typed.Content, cancellationToken);

        return new SkillMutationResult
        {
            Success = true,
            SkillName = normalizedName,
            Message = $"File '{normalizedPath}' saved successfully.",
            Files = [normalizedPath]
        }.ToJsonContentBlock($"onedrive://skills/{normalizedName}/{normalizedPath}").ToCallToolResult();
    });

    [Description("Update the SKILL.md manifest in a structured, spec-aware way. Uses elicitation so the client can confirm all metadata before writing.")]
    [McpServerTool(
        Title = "Update OneDrive Skill Manifest",
        Name = "onedrive_skills_editor_update_manifest",
        ReadOnly = false,
        OpenWorld = false,
        Destructive = false)]
    public static async Task<CallToolResult> OneDriveSkillsEditor_UpdateManifest(
        [Description("Name of the skill folder under /skills.")] string skillName,
        [Description("Updated description.")] string? description,
        [Description("Updated instructions body.")] string? instructions,
        [Description("Optional updated license field.")] string? license,
        [Description("Optional updated compatibility field.")] string? compatibility,
        [Description("Optional updated allowed-tools field.")] string? allowedTools,
        [Description("Optional updated metadata lines in key=value format.")] string? metadata,
        RequestContext<CallToolRequestParams> context,
        CancellationToken cancellationToken = default) =>
        await WithSkillFiles(context, async graph =>
        await context.WithStructuredContent(async () =>
    {
        var normalizedName = OneDriveSkillFiles.NormalizeSkillName(skillName);
        var drive = await graph.GetDefaultDriveAsync(cancellationToken)
                   ?? throw new Exception("Could not resolve default OneDrive.");

        var manifestPath = $"/{OneDriveSkillFiles.RootFolderName}/{normalizedName}/{OneDriveSkillFiles.SkillManifestName}";
        var existing = await graph.ReadTextFileAsync(drive, manifestPath, cancellationToken)
                       ?? throw new ValidationException($"Skill '{normalizedName}' is missing SKILL.md.");

        var parsed = SkillDocumentParser.Parse(existing, normalizedName);
        var typed = context.Elicit(
            new OneDriveSkillManifestInput
            {
                Name = normalizedName,
                Description = description ?? parsed.Description ?? string.Empty,
                Instructions = instructions ?? parsed.Body,
                License = license ?? parsed.License,
                Compatibility = compatibility ?? parsed.Compatibility,
                AllowedTools = allowedTools ?? parsed.AllowedTools,
                Metadata = metadata ?? SkillDocumentParser.RenderMetadataLines(parsed.Metadata)
            }, cancellationToken);
        typed.Name = normalizedName;

        var definition = BuildDefinition(typed);
        var manifest = SkillDocumentParser.Render(definition);
        await graph.WriteTextFileAsync(drive, manifestPath, manifest, cancellationToken);

        return new SkillMutationResult
        {
            Success = true,
            SkillName = normalizedName,
            Message = "SKILL.md updated successfully.",
            Files = [OneDriveSkillFiles.SkillManifestName],
            Warnings = definition.Warnings
        };
    }));

    [Description("Import a single text file into an existing OneDrive skill folder from a direct URL.")]
    [McpServerTool(
        Title = "Import OneDrive Skill File",
        Name = "onedrive_skills_editor_import_file",
        ReadOnly = false,
        OpenWorld = false,
        Destructive = false)]
    public static async Task<CallToolResult> OneDriveSkillsEditor_ImportFile(
        [Description("Name of the skill folder under /skills.")] string skillName,
        [Description("Direct file URL to download.")] string? fileUrl,
        [Description("Destination relative path inside the skill folder.")] string? relativePath,
        IServiceProvider serviceProvider,
        RequestContext<CallToolRequestParams> context,
        CancellationToken cancellationToken = default) =>
        await WithSkillFiles(context, async graph =>
        await context.WithStructuredContent(async () =>
    {
        var normalizedName = OneDriveSkillFiles.NormalizeSkillName(skillName);
        var typed = context.Elicit(
            new OneDriveSkillImportInput
            {
                FileUrl = fileUrl ?? string.Empty,
                RelativePath = relativePath ?? string.Empty
            }, cancellationToken);

        var normalizedPath = OneDriveSkillFiles.NormalizeRelativePath(typed.RelativePath);
        var (filename, content) = await serviceProvider.GetRequiredService<SkillFileDownloads>()
            .ReadAsync(typed.FileUrl, normalizedPath.Split('/')[^1], cancellationToken);
        if (normalizedPath.Equals(OneDriveSkillFiles.SkillManifestName, StringComparison.OrdinalIgnoreCase))
        {
            var manifest = SkillDocumentParser.Parse(content, normalizedName);
            if (manifest.Errors.Count > 0)
                throw new ValidationException(string.Join(" ", manifest.Errors));
        }

        var drive = await graph.GetDefaultDriveAsync(cancellationToken)
                   ?? throw new Exception("Could not resolve default OneDrive.");
        var folderPath = $"/{OneDriveSkillFiles.RootFolderName}/{normalizedName}";
        var targetPath = $"{folderPath}/{normalizedPath}";
        await graph.EnsureFolderExistsAsync(drive, targetPath[..targetPath.LastIndexOf('/')], cancellationToken);
        await graph.WriteTextFileAsync(drive, targetPath, content, cancellationToken);

        return new SkillMutationResult
        {
            Success = true,
            SkillName = normalizedName,
            Message = $"Imported '{filename}' into '{normalizedPath}'.",
            Files = [normalizedPath]
        };
    }));

    [Description("Delete an entire OneDrive skill folder after explicit confirmation.")]
    [McpServerTool(
        Title = "Delete OneDrive Skill",
        Name = "onedrive_skills_editor_delete_skill",
        ReadOnly = false,
        OpenWorld = false,
        Destructive = true)]
    public static async Task<CallToolResult> OneDriveSkillsEditor_DeleteSkill(
        [Description("Name of the skill folder under /skills.")] string skillName,
        RequestContext<CallToolRequestParams> context,
        CancellationToken cancellationToken = default)
        => await WithSkillFiles(context, async graph =>
    {
        var normalizedName = OneDriveSkillFiles.NormalizeSkillName(skillName);
        var drive = await graph.GetDefaultDriveAsync(cancellationToken)
                   ?? throw new Exception("Could not resolve default OneDrive.");

        await graph.DeleteAsync(context, drive, $"/{OneDriveSkillFiles.RootFolderName}/{normalizedName}", normalizedName, folder: true, cancellationToken);
        return Text($"OneDrive skill '{normalizedName}' deleted successfully!");
    });

    private static SkillWriteDefinition BuildDefinition(OneDriveSkillCreateInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        var name = ValidateSpecSkillName(input.Name);
        var description = ValidateDescription(input.Description);
        var metadata = SkillDocumentParser.ParseMetadataLines(input.Metadata);
        var warnings = new List<string>();

        if (!string.IsNullOrWhiteSpace(input.Compatibility) && input.Compatibility.Trim().Length > 500)
            warnings.Add("compatibility exceeds the recommended 500 character limit.");

        return new SkillWriteDefinition
        {
            Name = name,
            Description = description,
            License = string.IsNullOrWhiteSpace(input.License) ? null : input.License.Trim(),
            Compatibility = string.IsNullOrWhiteSpace(input.Compatibility) ? null : input.Compatibility.Trim(),
            AllowedTools = string.IsNullOrWhiteSpace(input.AllowedTools) ? null : input.AllowedTools.Trim(),
            Metadata = metadata,
            Body = string.IsNullOrWhiteSpace(input.Instructions)
                ? "# " + name + "\n\n## When to use this skill\nDescribe when this skill should be activated.\n\n## Instructions\nAdd the exact workflow the agent should follow.\n"
                : input.Instructions.Trim(),
            Warnings = warnings
        };
    }

    private static string ValidateSpecSkillName(string? skillName)
    {
        if (string.IsNullOrWhiteSpace(skillName))
            throw new ValidationException("name is required.");

        var normalized = OneDriveSkillFiles.NormalizeSkillName(skillName);
        if (normalized.Length > 64)
            throw new ValidationException("name must be 64 characters or less.");

        if (!Regex.IsMatch(normalized, "^[a-z0-9]+(?:-[a-z0-9]+)*$"))
            throw new ValidationException("name must contain only lowercase letters, numbers, and single hyphens, and it must not start or end with a hyphen.");

        return normalized;
    }

    private static string ValidateDescription(string? description)
    {
        if (string.IsNullOrWhiteSpace(description))
            throw new ValidationException("description is required.");

        var normalized = description.Trim();
        if (normalized.Length > 1024)
            throw new ValidationException("description must be 1024 characters or less.");

        return normalized;
    }

    private sealed class SkillMutationResult
    {
        public bool Success { get; set; }
        public string SkillName { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public List<string>? Files { get; set; }
        public List<string>? Warnings { get; set; }
    }

    private sealed class SkillInspectionResult
    {
        public string SkillName { get; set; } = string.Empty;
        public bool IsValid { get; set; }
        public string? Name { get; set; }
        public string? Description { get; set; }
        public string? License { get; set; }
        public string? Compatibility { get; set; }
        public string? AllowedTools { get; set; }
        public Dictionary<string, string> Metadata { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Warnings { get; set; } = [];
        public List<string> Errors { get; set; } = [];
        public string Body { get; set; } = string.Empty;
    }

    internal sealed class SkillWriteDefinition
    {
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string? License { get; set; }
        public string? Compatibility { get; set; }
        public string? AllowedTools { get; set; }
        public Dictionary<string, string> Metadata { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public string Body { get; set; } = string.Empty;
        public List<string> Warnings { get; set; } = [];
    }
}
