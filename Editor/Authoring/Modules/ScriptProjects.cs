#if UNITY_6000_7_OR_NEWER
using System;
using System.Collections.Generic;
using System.Linq;
using Unity.Services.CloudCode.Authoring.Editor.Scripts;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEditorInternal;
using UnityEngine;

namespace Unity.Services.CloudCode.Authoring.Editor.Modules
{
    readonly struct ScriptProject
    {
        public string Name { get; }
        public IReadOnlyList<string> SourceFiles { get; }
        public string OutputPath { get; }
        public IReadOnlyList<string> ReferencePaths { get; }

        public ScriptProject(string name, IReadOnlyList<string> sourceFiles, string outputPath,
            IReadOnlyList<string> referencePaths)
        {
            Name = name;
            SourceFiles = sourceFiles;
            OutputPath = outputPath;
            ReferencePaths = referencePaths;
        }
    }

    /// <summary>The scripts Unity compiles, read through GetProjects where Unity has it and GetAssemblies before that.</summary>
    static class ScriptProjects
    {
        internal static IEnumerable<ScriptProject> Editor() => Get(false);

        internal static IEnumerable<ScriptProject> Player() => Get(true);

        internal static string FindAssemblyDefinitionPath(string assemblyName)
        {
#if UNITY_7000_0_OR_NEWER
            return FindByDeclaredName(assemblyName);
#else
            return CompilationPipeline.GetAssemblyDefinitionFilePathFromAssemblyName(assemblyName);
#endif
        }

#if UNITY_7000_0_OR_NEWER
        static Dictionary<string, string> s_PathsByDeclaredName;

        static void InvalidateAssemblyDefinitionPaths() => s_PathsByDeclaredName = null;

        static string FindByDeclaredName(string assemblyName)
        {
            s_PathsByDeclaredName ??= ReadDeclaredNames();
            return s_PathsByDeclaredName.TryGetValue(assemblyName, out var path) ? path : null;
        }

        static Dictionary<string, string> ReadDeclaredNames()
        {
            var pathsByName = new Dictionary<string, string>();
            foreach (var guid in AssetDatabase.FindAssets("t:AssemblyDefinitionAsset"))
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                var asset = AssetDatabase.LoadAssetAtPath<AssemblyDefinitionAsset>(path);
                if (asset == null)
                    continue;

                try
                {
                    var name = JsonUtility.FromJson<AsmdefJsonData>(asset.text)?.name;
                    if (!string.IsNullOrEmpty(name))
                        pathsByName.TryAdd(name, path);
                }
                catch (ArgumentException)
                {
                    // An unparsable asmdef elsewhere must not hide the one being looked for.
                }
            }

            return pathsByName;
        }

        class AssemblyDefinitionChangeListener : AssetPostprocessor
        {
            static void OnPostprocessAllAssets(string[] imported, string[] deleted, string[] moved, string[] movedFrom)
            {
                if (imported.Concat(deleted).Concat(moved).Concat(movedFrom).Any(IsAssemblyDefinition))
                    InvalidateAssemblyDefinitionPaths();
            }

            static bool IsAssemblyDefinition(string path) =>
                path.EndsWith(".asmdef", StringComparison.OrdinalIgnoreCase);
        }
#endif

        static IEnumerable<ScriptProject> Get(bool player)
        {
#if UNITY_7000_0_OR_NEWER
            return CompilationPipeline.GetProjects(player ? ProjectTarget.Player : ProjectTarget.Editor)
                .Select(project => new ScriptProject(project.name, project.sourceFileRelativePaths,
                    project.outputPath, project.referencePaths));
#else
            return CompilationPipeline.GetAssemblies(player ? AssembliesType.Player : AssembliesType.Editor)
                .Select(assembly => new ScriptProject(assembly.name, assembly.sourceFiles, assembly.outputPath,
                    assembly.compiledAssemblyReferences));
#endif
        }
    }
}
#endif
