namespace NexusPdf.Application;

/// <summary>Only JSON crosses the local pipe to the worker. No passwords or document bytes.</summary>
public sealed record WorkspaceJob(string[] Files, string Output, string TaskFolder,
    bool Enhance = false, bool Ocr = false, bool Inspect = false, bool Compress = false,
    bool Merge = false, long TargetBytes = 0, string Engine = "paddle", string Language = "cyrillic",
    string Action = "process", string Query = "", string ResumeId = "");

public sealed record WorkspaceEvent(string Kind, string File = "", int Page = 0, string Detail = "", long Size = 0);

public static class ArchiveText
{
    public static string Normalize(string text) =>
        string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    public static string? Excerpt(string text, string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        int index = text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (index < 0) return null;
        int start = Math.Max(0, index - 44);
        int end = Math.Min(text.Length, index + Math.Min(query.Length, 120) + 66);
        if (start > 0 && char.IsLowSurrogate(text[start])) start--;
        if (end < text.Length && char.IsLowSurrogate(text[end])) end++;
        return (start > 0 ? "…" : "") + text[start..end] + (end < text.Length ? "…" : "");
    }
}
