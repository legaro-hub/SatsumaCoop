using System;
using System.Reflection;

namespace MSCCoop;

// One release version is shown in-game, negotiated by peers and used in the DLL name.
static class BuildIdentity
{
    public static readonly string Version = ReadVersion();
    static string ReadVersion()
    {
        var attributes = typeof(BuildIdentity).Assembly.GetCustomAttributes(typeof(AssemblyFileVersionAttribute), false);
        if (attributes.Length != 1) return "dev";
        return FormatVersion(((AssemblyFileVersionAttribute)attributes[0]).Version);
    }
    internal static string FormatVersion(string raw)
    {
        System.Version value;
        try { value = new System.Version(raw); }
        catch (ArgumentException) { return "dev"; }
        catch (FormatException) { return "dev"; }
        catch (OverflowException) { return "dev"; }
        if (value.Build < 0 || value.Revision != 0) return "dev";
        string version = value.Major.ToString(System.Globalization.CultureInfo.InvariantCulture) + "." +
            value.Minor.ToString(System.Globalization.CultureInfo.InvariantCulture) + "." +
            value.Build.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return raw == version + ".0" && version.Length <= 16 ? version : "dev";
    }
}
