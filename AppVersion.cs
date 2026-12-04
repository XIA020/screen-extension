using System;
using System.Reflection;

[assembly: AssemblyVersion(AppVersion.BinaryNumber)]
[assembly: AssemblyFileVersion(AppVersion.BinaryNumber)]
[assembly: AssemblyInformationalVersion(AppVersion.Number)]

internal static class AppVersion
{
    internal const string BinaryNumber = "0.4.1.0";
    internal const string Number = "0.4.1";
    internal const string CameraCompatibilityNumber = "0.4.0";
    internal static readonly string Channel = Number.IndexOf("-beta.", StringComparison.Ordinal) >= 0 ? "beta" : "stable";
    internal const string Tag = "v" + Number;
    internal static readonly Version Current = new Version(Number.Split('-')[0]);
}
