using System.IO;
using Unity.Services.CloudCode.Authoring.Editor.Projects.Settings;
using UnityEditor;
using UnityEngine;

namespace Unity.Services.CloudCode.Authoring.Editor.Projects.Dotnet
{
    static class DotnetExecutable
    {
        // Unity 7000 writes a global.json pinning the SDK it ships, so another SDK can't run in the project.
        internal static string Resolve(string configuredPath)
        {
#if UNITY_7000_0_OR_NEWER
            if (string.IsNullOrWhiteSpace(configuredPath)
                || configuredPath == DotnetRunner.k_DotnetDefaultPathFallback
                || configuredPath == CloudCodePreferences.k_DefaultDotnetPath)
            {
                var bundled = BundledPath();
                if (File.Exists(bundled))
                    return bundled;
            }
#endif
            return configuredPath;
        }

        internal static string DescribeFallback()
        {
            var resolved = Resolve(DotnetRunner.k_DotnetDefaultPathFallback);
            return resolved == DotnetRunner.k_DotnetDefaultPathFallback
                ? $"'{DotnetRunner.k_DotnetDefaultPathFallback}' from the system PATH"
                : $"the .NET SDK that ships with the Editor ({resolved})";
        }

        internal static string BundledPath()
        {
            var scripting = Application.platform == RuntimePlatform.OSXEditor
                ? Path.Combine(EditorApplication.applicationContentsPath, "Resources", "Scripting")
                : EditorApplication.applicationContentsPath;
            return Path.Combine(scripting, "DotNetSdk",
                Application.platform == RuntimePlatform.WindowsEditor ? "dotnet.exe" : "dotnet");
        }
    }
}
