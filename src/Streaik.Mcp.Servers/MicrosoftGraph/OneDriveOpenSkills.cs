using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using static Streaik.Mcp.Servers.MicrosoftGraph.GraphToolSupport;
using static Streaik.Mcp.Servers.MicrosoftGraph.OneDriveSkillFiles;

namespace Streaik.Mcp.Servers.MicrosoftGraph;

internal static class OneDriveOpenSkills
{
    [Description("List OpenSkills stored under /skills in the user's OneDrive.")]
    [McpServerTool(Title = "List OneDrive OpenSkills", Name = "onedrive_openskills_list", ReadOnly = true, OpenWorld = false, Destructive = false)]
    public static Task<CallToolResult> List(RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken = default) =>
        WithExceptionCheck(() => context.WithStructuredContent(async () =>
        {
            var files = context.Services!.GetRequiredService<OneDriveSkillFiles>();
            var drive = await files.GetDefaultDriveAsync(cancellationToken);
            var folders = await files.ListSkillFoldersAsync(drive, cancellationToken);
            var items = new List<OpenSkillSummary>(folders.Length);
            foreach (var folder in folders)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = NormalizeSkillName(folder);
                var text = await files.ReadTextFileAsync(drive, $"/{RootFolderName}/{name}/{SkillManifestName}", cancellationToken);
                if (string.IsNullOrWhiteSpace(text))
                    items.Add(new(folder));
                else
                {
                    var manifest = SkillDocumentParser.Parse(text, folder);
                    items.Add(new(string.IsNullOrWhiteSpace(manifest.Name) ? folder : manifest.Name, manifest.Description,
                        manifest.Metadata.Count == 0 ? null : manifest.Metadata, manifest.Warnings.Count == 0 ? null : manifest.Warnings));
                }
            }
            return new { items };
        }));

    [Description("Read the SKILL.md for a specific skill under /skills/{skillName}.")]
    [McpServerTool(Title = "Read OneDrive OpenSkills SKILL.md", Name = "onedrive_openskills_read", ReadOnly = true, OpenWorld = false, Destructive = false)]
    public static Task<CallToolResult> Read(
        [Description("Name of the skill folder under /skills.")] string skillName,
        RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken = default) =>
        ReadAsync(context, skillName, null, cancellationToken);

    [Description("Read a file by relative path within a skill folder under /skills/{skillName}.")]
    [McpServerTool(Title = "Read OneDrive OpenSkills file", Name = "onedrive_openskills_read_file", ReadOnly = true, OpenWorld = false, Destructive = false)]
    public static Task<CallToolResult> ReadFile(
        [Description("Name of the skill folder under /skills.")] string skillName,
        [Description("Relative path inside the skill folder (e.g. references/guide.md).")] string relativePath,
        RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken = default) =>
        ReadAsync(context, skillName, relativePath ?? "", cancellationToken);

    private static Task<CallToolResult> ReadAsync(RequestContext<CallToolRequestParams> context, string skillName, string? relativePath, CancellationToken ct) =>
        WithExceptionCheck(async () =>
        {
            if (string.IsNullOrWhiteSpace(skillName)) throw new ValidationException("Skill name is required.");
            if (relativePath is not null && string.IsNullOrWhiteSpace(relativePath)) throw new ValidationException("Relative path is required.");
            var name = NormalizeSkillName(skillName);
            var path = relativePath is null ? SkillManifestName : NormalizeRelativePath(relativePath);
            var files = context.Services!.GetRequiredService<OneDriveSkillFiles>();
            var drive = await files.GetDefaultDriveAsync(ct);
            var text = await files.ReadTextFileAsync(drive, $"/{RootFolderName}/{name}/{path}", ct);
            return Text(text ?? throw new GraphToolException(relativePath is null ? $"Skill '{name}' not found or missing SKILL.md." :
                $"File '{path}' not found in skill '{name}'."));
        });

    private sealed record OpenSkillSummary(string Name, string? Description = null, Dictionary<string, string>? Metadata = null, List<string>? Warnings = null);
}
