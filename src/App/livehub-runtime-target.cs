using System;
using System.Reflection;
using System.Runtime.Versioning;
using System.Runtime.InteropServices;

[assembly: SupportedOSPlatform("windows7.0")]

internal static partial class LiveHub
{
    // Report only the product runtime. No machine or user information.
    internal static string RuntimeReport()
    {
        var target = typeof(LiveHub).Assembly.GetCustomAttribute<TargetFrameworkAttribute>();
        // The machine-readable report also crosses legacy OEM/ANSI pipes.
        // The default encoder escapes non-ASCII characters without changing the parsed name.
        return System.Text.Json.JsonSerializer.Serialize(new {
            product = JuboBrand.Product, edition = "C#", version = typeof(LiveHub).Assembly.GetName().Version.ToString(3),
            runtime = RuntimeInformation.FrameworkDescription, target = target?.FrameworkName,
            architecture = RuntimeInformation.ProcessArchitecture.ToString()
        });
    }
}
