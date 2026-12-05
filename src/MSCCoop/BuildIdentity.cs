using System;
using System.Reflection;

namespace MSCCoop;

// The build script stamps FileVersion without changing the assembly identity.
// The same label is shown in-game, negotiated by peers and used in the DLL name.
static class BuildIdentity
{
    public static readonly string Version = ReadVersion();
    static string ReadVersion()
    {
        var attributes = typeof(BuildIdentity).Assembly.GetCustomAttributes(typeof(AssemblyFileVersionAttribute), false);
        if (attributes.Length != 1) return "0.3.16-dev";
        System.Version value;
        try { value = new System.Version(((AssemblyFileVersionAttribute)attributes[0]).Version); }
        catch (ArgumentException) { return "0.3.16-dev"; }
        catch (FormatException) { return "0.3.16-dev"; }
        catch (OverflowException) { return "0.3.16-dev"; }
        string prefix = value.Major + "." + value.Minor + "." + value.Build;
        return value.Revision > 0 ? prefix + "-b" + value.Revision.ToString("D3", System.Globalization.CultureInfo.InvariantCulture) : prefix + "-dev";
    }
}
