using System;
using System.Reflection;
using System.Runtime.Versioning;

internal static partial class HardeningTests
{
    private static void TestModernRuntime()
    {
        var expected = ".NETCoreApp,Version=v" + Environment.Version.Major + ".0";
        string target = hub.Assembly.GetCustomAttribute<TargetFrameworkAttribute>()?.FrameworkName;
        Check(target == expected && Environment.Version.Major >= 10 && Environment.Is64BitProcess,
            "启动器与测试宿主均使用稳定 SDK 对应的现代 .NET Windows x64 运行时");
    }
}
