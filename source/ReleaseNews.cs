using System.Reflection;

namespace SpireAutopilot;

internal static class ReleaseNews
{
    internal static string Title { get; }
    internal static string Id { get; }
    internal static IReadOnlyList<(string Caption, string Detail)> Items { get; }

    static ReleaseNews()
    {
        // CheckReleaseNews validates the Markdown and embeds only this version's announcement.
        var block = typeof(ReleaseNews).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == "SpireAutopilot.ReleaseNews").Value!;
        var lines = block.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        // Preserve read status across CRLF/LF builds and refresh revised announcements.
        Id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(string.Join("\n", lines.Skip(2)))));
        Title = lines[2]["### ".Length..];
        Items = lines.Skip(3).Select(line =>
        {
            var parts = line["- **".Length..].Split("** ", 2, StringSplitOptions.TrimEntries);
            return (parts[0], parts[1]);
        }).ToArray();
    }
}
