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

        // AntdUI publishes multiple targets under the same assembly version.
        var ui = typeof(AntdUI.Button).Assembly;
        string framework = ui.GetCustomAttribute<TargetFrameworkAttribute>()?.FrameworkName;
        var uiTarget = framework == null ? null : new FrameworkName(framework);
        string platform = ui.GetCustomAttribute<TargetPlatformAttribute>()?.PlatformName;
        Check(uiTarget?.Identifier == ".NETCoreApp" && uiTarget.Version.Major >= 10
            && uiTarget.Version.Major <= Environment.Version.Major
            && platform?.StartsWith("Windows", StringComparison.OrdinalIgnoreCase) == true,
            "AntdUI 使用当前宿主支持的现代 .NET Windows 程序集");
        CheckModernDependency(typeof(Microsoft.Web.WebView2.WinForms.WebView2).Assembly);
    }

    private static void CheckModernDependency(Assembly assembly)
    {
        string name = assembly.GetCustomAttribute<TargetFrameworkAttribute>()?.FrameworkName;
        var target = name == null ? null : new FrameworkName(name);
        Check(target?.Identifier == ".NETCoreApp" && target.Version.Major <= Environment.Version.Major,
            assembly.GetName().Name + " 使用当前宿主支持的现代 .NET 程序集");
    }
}
