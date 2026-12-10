using UnityEditor;
using UnityEngine;

namespace Unity.Services.CloudCode.Authoring.Editor.Projects.Settings
{
    class CloudCodePreferences : ICloudCodePreferences
    {
        const string k_NodeJsKey = "NodeJsPath";
        const string k_NpmKey = "NpmPath";
        const string k_ExternalEditorPath = "ExternalEditorPath";
        const string k_ExternalEditorArgsFormat = "ExternalEditorArgsFormat";
        const string k_DotnetPath = "DotnetPath";

        // Cloud Code scripts depend on it, so a new Node.js path reimports them and re-reads their in-script parameters.
        internal const string k_NodeJsPathDependency = "CloudCode/NodeJsPath";

        static string s_RegisteredNodeJsPath;

        public string ExternalEditorPath { get; set; }
        public string ExternalEditorArgsFormat { get; set; }
        // Linux install locations vary by distro and install method (/usr/share/dotnet,
        // /usr/lib/dotnet, ~/.dotnet), but all of them put "dotnet" on PATH.
        internal const string k_DefaultDotnetPath =
#if UNITY_EDITOR_WIN || UNITY_EDITOR_LINUX
            "dotnet";
#else
            "/usr/local/share/dotnet/dotnet";
#endif

        public string DotnetPath { get; set; } = k_DefaultDotnetPath;

        public string NodeJsPath { get; set; } =
#if UNITY_EDITOR_WIN
            @"C:\Program Files\nodejs\node.exe";
#elif UNITY_EDITOR_LINUX
            "/usr/bin/node";
#else
            "/usr/local/bin/node";
#endif
        public string NpmPath { get; set; } =
#if UNITY_EDITOR_WIN
            @"C:\Program Files\nodejs\node_modules\npm\bin\npm-cli.js";
#elif UNITY_EDITOR_LINUX
            "/usr/bin/npm";
#else
            "/usr/local/bin/npm";
#endif

        internal CloudCodePreferences()
        {
            LoadFromEditorPrefs();
        }

        public void LoadFromEditorPrefs()
        {
            NpmPath = EditorPrefs.GetString(k_NpmKey, NpmPath);
            NodeJsPath = EditorPrefs.GetString(k_NodeJsKey, NodeJsPath);
            DotnetPath = EditorPrefs.GetString(k_DotnetPath, DotnetPath);
            ExternalEditorPath = EditorPrefs.GetString(k_ExternalEditorPath, ExternalEditorPath);
            ExternalEditorArgsFormat = EditorPrefs.GetString(k_ExternalEditorArgsFormat, ExternalEditorArgsFormat);
        }

        public void WriteToEditorPrefs()
        {
            EditorPrefs.SetString(k_NpmKey, NpmPath);
            EditorPrefs.SetString(k_NodeJsKey, NodeJsPath);
            EditorPrefs.SetString(k_DotnetPath, DotnetPath);
            EditorPrefs.SetString(k_ExternalEditorPath, ExternalEditorPath);
            EditorPrefs.SetString(k_ExternalEditorArgsFormat, ExternalEditorArgsFormat);

            if (NodeJsPath != s_RegisteredNodeJsPath)
            {
                RegisterNodeJsPathDependency(NodeJsPath);
                AssetDatabase.Refresh();
            }
        }

        [InitializeOnLoadMethod]
        internal static void RegisterSavedNodeJsPathDependency()
        {
            RegisterNodeJsPathDependency(new CloudCodePreferences().NodeJsPath);
        }

        static void RegisterNodeJsPathDependency(string nodeJsPath)
        {
            s_RegisteredNodeJsPath = nodeJsPath;
            AssetDatabase.RegisterCustomDependency(k_NodeJsPathDependency, Hash128.Compute(nodeJsPath ?? string.Empty));
        }
    }
}
