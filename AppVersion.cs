using System;
using System.Reflection;

[assembly: AssemblyVersion(AppVersion.Number)]
[assembly: AssemblyFileVersion(AppVersion.Number)]
[assembly: AssemblyInformationalVersion(AppVersion.Number)]

internal static class AppVersion
{
    internal const string Number = "0.3.0";
    internal static readonly Version Current = new Version(Number);
}
