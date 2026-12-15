namespace allstarr.Core.ManagedFiles;

/// <summary>
/// Names Windows keeps for devices (CON, PRN, AUX, NUL, COM1–9, LPT1–9 and a few more), which it refuses as file or
/// folder names with any extension ("CON.flac", "nul.tar.gz"). A library or share opened from Windows cannot read a
/// song or album stored under one.
/// </summary>
public static class ReservedFileNames
{
    /// <summary>Whether Windows reads <paramref name="name"/> as a device: its part before the first dot, spaces trimmed.</summary>
    public static bool IsReserved(string name)
    {
        var dot = name.IndexOf('.');
        var stem = (dot < 0 ? name : name[..dot]).TrimEnd(' ');
        return stem.Equals("CON", StringComparison.OrdinalIgnoreCase) || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
               stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
               stem.Equals("CLOCK$", StringComparison.OrdinalIgnoreCase) || stem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) ||
               stem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase) ||
               stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                                    stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
               stem[3] is >= '1' and <= '9' or '¹' or '²' or '³';
    }

    /// <summary>The name with an underscore after a reserved stem ("CON" becomes "CON_", "CON.flac" "CON_.flac").</summary>
    public static string Avoid(string name)
    {
        if (!IsReserved(name)) return name;
        var dot = name.IndexOf('.');
        var stem = (dot < 0 ? name : name[..dot]).TrimEnd(' ');
        return stem + "_" + name[stem.Length..];
    }
}
