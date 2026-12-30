namespace allstarr.Services.Admin;

public static class AdminHelperService
{
    /// <summary>Hides a secret; <paramref name="showLast"/> characters stay readable so a person can tell two apart.</summary>
    public static string MaskValue(string? value, int showLast = 0)
    {
        if (string.IsNullOrEmpty(value)) return "(not set)";
        return value.Length <= showLast ? "***" : "***" + value[^showLast..];
    }

    public static string FormatFileSize(long bytes)
    {
        string[] sizes = { "B", "KB", "MB", "GB", "TB" };
        double len = bytes;
        int order = 0;
        while (len >= 1024 && order < sizes.Length - 1)
        {
            order++;
            len = len / 1024;
        }
        return $"{len:0.##} {sizes[order]}";
    }
}
