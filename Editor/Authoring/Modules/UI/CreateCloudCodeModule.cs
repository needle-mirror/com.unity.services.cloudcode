#if UNITY_6000_7_OR_NEWER
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Unity.Services.CloudCode.Authoring.Editor.Analytics;
using Unity.Services.CloudCode.Authoring.Editor.Scripts;
using Unity.Services.CloudCode.Editor.Shared.Infrastructure.IO;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;
using SharedLogger = Unity.Services.CloudCode.Editor.Shared.Logging.Logger;

#if UNITY_6000_4_OR_NEWER
using BaseClass = UnityEditor.ProjectWindowCallback.AssetCreationEndAction;
using ActionIdentifier = UnityEngine.EntityId;
#else
using BaseClass = UnityEditor.ProjectWindowCallback.EndNameEditAction;
using ActionIdentifier = System.Int32;
#endif

using Unity.Services.CloudCode.Authoring.Editor.Core.Analytics;

using Unity.Services.CloudCode.Authoring.Editor.Core.Modules.Exceptions;

namespace Unity.Services.CloudCode.Authoring.Editor.Modules.UI
{
    class CreateCloudCodeModule : BaseClass
    {
        // Const for referencing asset and template paths
        internal const string k_DefaultCloudCodeScriptName = "MyCloudCodeScript";
        internal const string k_CloudCodeClientTemplateName = "CloudCodeModuleClientTemplate";
        internal const string k_CloudCodeCloudTemplateName = "CloudCodeModuleCloudTemplate";
        internal const string k_CloudCodeAssemblyTemplateName = "CloudCodeModuleAssemblyTemplate";

        const string k_AssetsRoot = "Assets";
        const string k_ClientDirName = "Client";
        const string k_CloudDirName = "Cloud";

        static readonly string k_CloudCodeLocalAssetPath =
            PathUtils.Join(CloudCodePackage.EditorPath, "Authoring", "Modules", "UI", "Assets");

        static readonly string k_CloudCodeTemplateAssetPath =
            PathUtils.Join(CloudCodePackage.EditorPath, "Authoring", "Scripts", "Templates~");

        internal virtual string TemplateRootPath => k_CloudCodeTemplateAssetPath;

        static readonly string k_CloudCodeModuleDefinitionPath = PathUtils.Join(CloudCodePackage.EditorPath,
            "Authoring", "Modules", "CloudCodeModule.cs");

        static readonly string k_CloudCodeAssemblyApisPath = PathUtils.Join(CloudCodePackage.RootPath,
            "Runtime", "Unity.Services.CloudCode.Apis", "Unity.Services.CloudCode.Apis.asmdef");

        static readonly string k_CloudCodeAssemblyCorePath  = PathUtils.Join(CloudCodePackage.RootPath,
            "Runtime", "Unity.Services.CloudCode.Core", "Unity.Services.CloudCode.Core.asmdef");

        [MenuItem("Assets/Create/Services/Cloud Code Module Script", false, 68)]
        public static void CreateModuleFile()
        {
            // We use ActionIdentifier so the alias automatically
            // resolves to the correct type based on the Unity version.
            // ReSharper disable once PreferConcreteValueOverDefault
            // ReSharper disable once ConvertToConstant.Local
            var instanceId = new ActionIdentifier();

            var scriptIcon = (Texture2D)EditorGUIUtility.IconContent("cs Script Icon").image;
            ProjectWindowUtil.StartNameEditingIfProjectWindowExists(
                instanceId,
                CreateInstance<CreateCloudCodeModule>(),
                k_DefaultCloudCodeScriptName,
                scriptIcon,
                null);
        }

        // Called when the User finishes Name editing of the cloud code modules script
        public override void Action(ActionIdentifier instanceId, string assetPath, string resourceFile)
        {
            ValidateAndCreateCloudCodeModule(assetPath);
        }

        internal void ValidateAndCreateCloudCodeModule(string assetPath)
        {
            var directoryPath = Path.GetDirectoryName(assetPath) !;
            var editActionScriptName = RemoveScriptExtension(Path.GetFileName(assetPath));

            var asmdefsInDir = Directory.GetFiles(directoryPath, "*.asmdef");
            if (asmdefsInDir.Length > 1)
            {
                ShowErrorDialog(CloudCodeSetupError.MultipleAsmdefs);
                return;
            }
            if (asmdefsInDir.Length == 1 && AsmdefJsonData.IsUnreadable(asmdefsInDir[0]))
            {
                ShowErrorDialog(CloudCodeSetupError.ModuleAsmdefCorrupted);
                return;
            }
            if (asmdefsInDir.Length == 1 && !DirectoryHasCloudCodeAsmdef(directoryPath))
            {
                ShowErrorDialog(CloudCodeSetupError.AsmdefNotPartOfModule);
                return;
            }

            if (ShouldCreateNewCloudCodeModule(directoryPath))
            {
                // Module name starts empty; the creation window requires the user to enter it.
                editActionScriptName = GetUniqueSanitizedName(assetPath, ".cs");
                assetPath = PathUtils.Join(directoryPath, editActionScriptName);
                CreateCloudCodeModuleWindow.Show(editActionScriptName, assetPath, string.Empty,
                    (moduleName, cloudScriptName, cloudAssemblyName, clientAssemblyName) =>
                    {
                        return CreateNewCloudCodeModule(directoryPath, moduleName, cloudScriptName,
                            cloudAssemblyName, clientAssemblyName);
                    });
                return;
            }

            if (TryAddScriptToExistingModule(directoryPath, editActionScriptName, out var scripts))
                WarnIfNameSanitized(editActionScriptName, scripts.CloudScript);
        }

        /// <summary>
        /// Adds a cloud/client script pair to the Cloud Code module that owns <paramref name="directoryPath"/>,
        /// which must be the folder holding the module's server Assembly Definition. Creates no assembly
        /// definition and does not touch the module asset. Returns false when an improper-setup condition was
        /// reported through <see cref="ShowErrorDialog"/>, and throws when writing the scripts fails.
        /// </summary>
        internal bool TryAddScriptToExistingModule(
            string directoryPath, string scriptName, out CreatedModuleScripts scripts)
        {
            scripts = default;

            // Module Scripts can ONLY be at the same directory level as the Server Asmdef.
            if (!IsValidCloudCodeServerDirectory(directoryPath, out var associatedModule))
                return false;

            return TryAddScriptToModule(associatedModule, scriptName, out scripts);
        }

        /// <summary>
        /// Adds a cloud/client script pair to <paramref name="module"/>. Takes the module rather than a folder
        /// so a caller already holding one does not go back through <see cref="IsValidCloudCodeServerDirectory"/>,
        /// which resolves a folder to the first module whose cloud assembly name matches. Returns false when an
        /// improper-setup condition was reported through <see cref="ShowErrorDialog"/>, and throws when writing
        /// the scripts fails.
        /// </summary>
        internal bool TryAddScriptToModule(
            CloudCodeModule module, string scriptName, out CreatedModuleScripts scripts)
        {
            scripts = default;

            if (module == null)
                throw new ArgumentNullException(nameof(module));

            // Verify the Client + Server Asmdef configurations.
            if (!ModuleHasValidAsmdefFiles(module))
                return false;

            scripts = CreateClientAndServerScriptsOnly(module, scriptName);
            return true;
        }

        /// <summary>
        /// Loads the Cloud Code module a <c>.ccmu</c> asset path names. The module asset is the only accepted
        /// spelling because it is what names the cloud and client assembly definitions; a folder can hold more
        /// than one module, and a module folder's name is not tied to the module. The <c>Assets/</c> prefix is
        /// matched case-insensitively and filled in when absent, matching the other CLI path arguments.
        /// </summary>
        internal static CloudCodeModule ResolveModule(string modulePath)
        {
            if (string.IsNullOrWhiteSpace(modulePath))
                throw new ArgumentException("A module path is required.");

            var path = modulePath.Replace('\\', '/').Trim().Trim('/');

            if (!path.EndsWith(CloudCodeModuleResources.FileExtension, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException(
                    $"'{path}' is not a Cloud Code module asset. Give the path to the module's " +
                    $"{CloudCodeModuleResources.FileExtension} file, not its folder.");

            // AssetDatabase lookups are case-sensitive, so the prefix is rewritten rather than just accepted.
            path = path.StartsWith(k_AssetsRoot + "/", StringComparison.OrdinalIgnoreCase)
                ? k_AssetsRoot + path.Substring(k_AssetsRoot.Length)
                : k_AssetsRoot + "/" + path;

            var module = AssetDatabase.LoadAssetAtPath<CloudCodeModule>(path);
            if (module == null)
                throw new ArgumentException($"No Cloud Code module could be loaded from '{path}'.");

            return module;
        }

        bool ShouldCreateNewCloudCodeModule(string directoryPath)
        {
            // The module is created in its own <ModuleName> child folder, so unrelated Cloud/Client folders
            // in the selected folder no longer imply a module lives here. Treat the folder as an existing
            // module (i.e. add-script flow) only when it holds a module asset or a matching Cloud Code asmdef.
            return !DirectoryHasCloudCodeAsmdef(directoryPath) && !DirectoryHasModule(directoryPath);
        }

        static bool DirectoryHasModule(string directoryPath)
        {
            // The presence of a module file means a module already lives here. A corrupt module that fails
            // to import must still block creating another over it, so this deliberately does not load the
            // asset (LoadAssetAtPath would return null for a malformed or not-yet-imported .ccmu).
            return Directory.GetFiles(directoryPath, "*" + CloudCodeModuleResources.FileExtension).Length > 0;
        }

        bool DirectoryHasCloudCodeAsmdef(string directoryPath)
        {
            // Verify directory for missing Asmdefs
            string[] allAsmdefAtPath = Directory.GetFiles(directoryPath, "*.asmdef");
            if (allAsmdefAtPath.Length != 1)
                return false;

            // Grab the AsmdefJsonData for the Asmdef in question
            var possibleAsmdef = AssetDatabase.LoadAssetAtPath<AssemblyDefinitionAsset>(allAsmdefAtPath[0]);
            AsmdefJsonData jsonAsmdef = AsmdefJsonData.ParseAssemblyDefinitionAsset(possibleAsmdef);
            if (jsonAsmdef == null)
                return false;

            // With valid Server asmdef, cross check against known Cloud Code Modules.
            var allCloudCodeModules = CloudCodeAuthoringServices.Instance.GetService
                <CloudCodeModuleCollection>().ToList();
            foreach (var cloudCodeModule in allCloudCodeModules)
            {
                if (cloudCodeModule.CloudAssemblyDefinition == null ||
                    cloudCodeModule.ClientAssemblyDefinition == null)
                {
                    Debug.LogWarning($"Encountered Corrupted Client or Cloud Assembly definition! " +
                        $"Cloud Code Module: {cloudCodeModule.name}");
                    continue;
                }

                if (jsonAsmdef.HasNameThatMatches(cloudCodeModule.CloudAssemblyDefinition) ||
                    jsonAsmdef.HasNameThatMatches(cloudCodeModule.ClientAssemblyDefinition))
                    return true;
            }

            return false;
        }

        // Case-insensitive: users type the extension in any case, and .CS is still a C# file.
        internal static string RemoveScriptExtension(string scriptName)
        {
            const string extension = ".cs";
            return scriptName.Length > extension.Length
                && scriptName.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
                ? scriptName.Substring(0, scriptName.Length - extension.Length)
                : scriptName;
        }

        // Adding to a module skips the creation window, so a changed name is otherwise never shown.
        internal static void WarnIfNameSanitized(string typedName, string createdScriptPath)
        {
            // The sanitizer normalizes to NFC, which alone must not count as a change.
            if (ClassNameSanitizer.Sanitize(typedName) == typedName.Normalize(NormalizationForm.FormC))
                return;

            SharedLogger.LogWarning(NameSanitizedWarning(typedName, Path.GetFileNameWithoutExtension(createdScriptPath)));
        }

        internal static string NameSanitizedWarning(string typedName, string createdName)
            => $"Script name \"{typedName}\" contains characters that aren't allowed in a class name, "
            + $"so it was created as \"{createdName}\".";

        string GetUniqueSanitizedName(string assetPath, string fileExtension)
        {
            var assetName = Path.GetFileName(assetPath);
            var assetDir = Path.GetDirectoryName(assetPath);

            assetName = RemoveScriptExtension(assetName);

            var sanitizedAssetName = ClassNameSanitizer.Sanitize(assetName);

            var sanitizedPath  = PathUtils.Join(assetDir !, sanitizedAssetName + fileExtension);
            var uniquePath = AssetDatabase.GenerateUniqueAssetPath(sanitizedPath);
            return Path.GetFileNameWithoutExtension(uniquePath);
        }

        /// <summary>
        /// Creates the module asset and its Cloud + Client assembly definitions. With
        /// <paramref name="createScripts"/> false the module is left empty, for callers that add the
        /// first script separately; note Unity emits no assembly for an asmdef holding no scripts, so
        /// such a module has nothing to deploy until one is added.
        /// </summary>
        internal bool CreateNewCloudCodeModule(string moduleDirPath, string moduleName, string scriptNameCloud,
            string assemblyNameCloud, string assemblyNameClient, bool createScripts = true)
        {
            string modulePath = null;
            string moduleClientPath = null;
            string moduleCloudPath = null;
            string createdModuleDirPath = null;
            string createdScriptPathCloud = null;
            bool createdClientDir = false;
            bool createdCloudDir = false;
            var writtenFiles = new List<string>();

            // Attempt creation of all Cloud Code Script and dependencies.
            // On failure, ensure a clean state by wiping out any transient created artifacts.
            try
            {
                // First check for duplicate Module Names
                if (AssemblyNameConflicts(assemblyNameCloud, out string foundCloudPath, out string foundCloudName))
                    throw new AssemblyNameConflictException(CloudCodeSetupMessages.AssemblyNameConflict(foundCloudName, foundCloudPath));

                if (AssemblyNameConflicts(assemblyNameClient, out string foundClientPath, out string foundClientName))
                    throw new AssemblyNameConflictException(CloudCodeSetupMessages.AssemblyNameConflict(foundClientName, foundClientPath));

                // Parent all module files under a folder named after the module. Reuse the folder if it
                // already exists; a folder that already contains a module is a conflict.
                var moduleDir = PathUtils.Join(moduleDirPath, moduleName);
                if (Directory.Exists(moduleDir))
                {
                    // Only reachable once the module has lost its asmdefs: an intact one trips
                    // the assembly name check above first.
                    if (DirectoryHasModule(moduleDir))
                        throw new ModuleAlreadyExistsException(CloudCodeSetupMessages.ModuleAlreadyExists(moduleName, moduleDir));
                }
                else
                {
                    Directory.CreateDirectory(moduleDir);
                    createdModuleDirPath = moduleDir;
                }
                moduleDirPath = moduleDir;

                modulePath = PathUtils.Join(moduleDirPath, $"{moduleName}{CloudCodeModuleResources.FileExtension}");

                // Create both Client and Cloud Directories in preparation for modules.
                moduleClientPath = PathUtils.Join(moduleDirPath, k_ClientDirName);
                moduleCloudPath = PathUtils.Join(moduleDirPath, k_CloudDirName);

                var existingAsmdefPath = new[] { moduleClientPath, moduleCloudPath }
                    .Where(Directory.Exists)
                    .SelectMany(dir => Directory.GetFiles(dir, "*.asmdef"))
                    .FirstOrDefault();
                if (existingAsmdefPath != null)
                    throw new AssemblyNameConflictException(CloudCodeSetupMessages.AssemblyFileExists(existingAsmdefPath));

                createdClientDir = !Directory.Exists(moduleClientPath);
                createdCloudDir = !Directory.Exists(moduleCloudPath);
                Directory.CreateDirectory(moduleClientPath);
                Directory.CreateDirectory(moduleCloudPath);

                // Create both Client and Cloud Assemblies in corresponding directories
                var(asmdefClient, asmdefPathClient) = CreateAssembly(assemblyNameClient, true, moduleDirPath, writtenFiles);
                var(asmdefCloud, asmdefPathCloud) = CreateAssembly(assemblyNameCloud, false, moduleDirPath, writtenFiles);

                // Save the assemblies so they get a uniquely assigned Unity GUID to reference within the module.
                AssetDatabase.SaveAssets();
                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

                // Link the Client Asmdef to the Cloud one and save it.
                asmdefClient.AddAssemblyReferenceAtPath(asmdefPathCloud);
                asmdefClient.SerializeToPath(asmdefPathClient);
                var asmdefReferenceCloud = AssetDatabase.LoadAssetAtPath<AssemblyDefinitionAsset>(asmdefPathCloud);
                var asmdefReferenceClient = AssetDatabase.LoadAssetAtPath<AssemblyDefinitionAsset>(asmdefPathClient);
                asmdefReferenceCloud.name = asmdefCloud.name;
                asmdefReferenceClient.name = asmdefClient.name;

                // Sanity check if in case the template is broken
                AsmdefJsonData jsonAsmdef = AsmdefJsonData.ParseAssemblyDefinitionAsset(asmdefReferenceCloud);
                // Validates the asmdef this flow just wrote from the template, so only a broken
                // package install reaches here.
                if (jsonAsmdef == null || jsonAsmdef.references == null || !AsmdefHasRequiredCoreApiRef(jsonAsmdef))
                    throw new AssemblyMissingReferencesException(CloudCodeSetupMessages.AssemblyMissingReferences);

                // Create the Cloud Code module. As it is a custom asset (CloudCodeModuleImporter
                // ScriptedImporter), the JSON is written to disk and the asset is built by the importer.
                writtenFiles.Add(modulePath);
                File.WriteAllText(modulePath, CloudCodeModule.ToJson(asmdefReferenceCloud, asmdefReferenceClient));

                if (createScripts)
                {
                    // Create the Scripts
                    var fullAssetPathCloud = PathUtils.Join(moduleCloudPath, $"{scriptNameCloud}.cs");
                    var sanitizedNameCloud = GetUniqueSanitizedName(fullAssetPathCloud, ".cs");

                    var fullAssetPathClient = PathUtils.Join(moduleClientPath, $"{sanitizedNameCloud}Client.cs");
                    var sanitizedNameClient = GetUniqueSanitizedName(fullAssetPathClient, ".cs");

                    var sanitizedNamespace = NamespaceSanitizer.Sanitize(asmdefCloud.name);

                    createdScriptPathCloud = CreateCloudCodeScript(moduleCloudPath, false, k_CloudCodeClientTemplateName,
                        k_CloudCodeCloudTemplateName, sanitizedNameClient, sanitizedNameCloud, sanitizedNamespace, writtenFiles);
                    CreateCloudCodeScript(moduleClientPath, true, k_CloudCodeClientTemplateName,
                        k_CloudCodeCloudTemplateName, sanitizedNameClient, sanitizedNameCloud, sanitizedNamespace, writtenFiles);
                }
            }
            catch (Exception e)
            {
                // Only remove what this attempt created - a reused folder may hold unrelated user assets.
                // FileUtil.DeleteFileOrDirectory also removes paths not yet imported into the AssetDatabase.
                foreach (var path in writtenFiles)
                    DeleteWithMeta(path);
                if (createdClientDir)
                    DeleteWithMeta(moduleClientPath);
                if (createdCloudDir)
                    DeleteWithMeta(moduleCloudPath);
                if (createdModuleDirPath != null)
                    DeleteWithMeta(createdModuleDirPath);

                Debug.LogError($"Error when creating a new Cloud Code module: {e.Message}");
                ShowErrorDialog(CloudCodeSetupMessages.CreationFailure(e.Message));
                CloudCodeAuthoringServices.Instance.GetService<CloudModuleCreationAnalytics>()
                    .SendCloudCodeModuleCreatedEvent(
                        ModuleType.CloudCodeModule,
                        AnalyticsErrorCode.FromException(e),
                        AnalyticsErrorData.FromException(e));
                return false;
            }
            finally
            {
                AssetDatabase.SaveAssets();
                AssetDatabase.Refresh();
            }

            CloudCodeAuthoringServices.Instance.GetService<CloudModuleCreationAnalytics>().SendCloudCodeModuleCreatedEvent(ModuleType.CloudCodeModule);

            CloudCodeCreatedAssetFramer.FrameAfterReload(createdScriptPathCloud);

            return true;
        }

        string CreateCloudCodeScript(string scriptOutputPath, bool isClient, string clientTemplateName,
            string serverTemplateName, string sanitizedClientName, string sanitizedServerName, string sanitizedNamespace,
            List<string> writtenFiles)
        {
            // Copy the Cloud Code Script template and insert the user chosen script name.
            var scriptDir = isClient ? k_ClientDirName : k_CloudDirName;
            var templateName = isClient ? clientTemplateName : serverTemplateName;
            var targetName = isClient ? sanitizedClientName : sanitizedServerName;
            var scriptTemplatePath = PathUtils.Join(TemplateRootPath, scriptDir, $"{templateName}.cs");
            var scriptTemplateRaw = File.ReadAllText(scriptTemplatePath);

            // Templates can have both Cloud and Client replacements within them
            var scriptTemplateNew = scriptTemplateRaw.Replace(clientTemplateName, sanitizedClientName);
            scriptTemplateNew = scriptTemplateNew.Replace(serverTemplateName, sanitizedServerName);
            scriptTemplateNew = scriptTemplateNew.Replace(k_CloudCodeAssemblyTemplateName, sanitizedNamespace);

            var scriptDestPath = PathUtils.Join(scriptOutputPath, $"{targetName}.cs");
            writtenFiles.Add(scriptDestPath);
            File.WriteAllText(scriptDestPath, scriptTemplateNew);
            return scriptDestPath;
        }

        (AsmdefJsonData, string) CreateAssembly(string assemblyName, bool isClient, string moduleRootPath, List<string> writtenFiles)
        {
            var assemblyDir = isClient ? k_ClientDirName : k_CloudDirName;
            var template = isClient ? k_CloudCodeClientTemplateName : k_CloudCodeCloudTemplateName;

            // Grab the template Assembly to duplicate
            var assemblyTemplatePath = PathUtils.Join(TemplateRootPath, assemblyDir, $"{template}.asmdef");
            var asmdefTemplate = AsmdefJsonData.DeserializeFromPath(assemblyTemplatePath);

            // Assign the template the user given name of the module and copy it
            asmdefTemplate.name = assemblyName;
            var assemblyDestPath = PathUtils.Join(moduleRootPath, assemblyDir, $"{assemblyName}.asmdef");
            writtenFiles.Add(assemblyDestPath);
            asmdefTemplate.SerializeToPath(assemblyDestPath);

            return (asmdefTemplate, assemblyDestPath);
        }

        internal static void DeleteWithMeta(string path)
        {
            FileUtil.DeleteFileOrDirectory(path);
            var metaPath = $"{path}.meta";
            if (File.Exists(metaPath))
                FileUtil.DeleteFileOrDirectory(metaPath);
        }

        bool IsValidCloudCodeServerDirectory(string directoryPath, out CloudCodeModule foundModule)
        {
            foundModule = null;

            // Verify directory for missing Asmdefs (improper setup)
            string[] allAsmdefAtPath = Directory.GetFiles(directoryPath, "*.asmdef");
            if (allAsmdefAtPath.Length == 0)
            {
                ShowErrorDialog(CloudCodeSetupError.ScriptRequiresCloudAsmdef);
                return false;
            }

            // Verify directory for multiple Asmdefs (improper setup)
            if (allAsmdefAtPath.Length > 1)
            {
                ShowErrorDialog(CloudCodeSetupError.MultipleAsmdefs);
                return false;
            }

            // Grab the AsmdefJsonData for the Asmdef in question
            var possibleAsmdef = AssetDatabase.LoadAssetAtPath<AssemblyDefinitionAsset>(allAsmdefAtPath[0]);
            AsmdefJsonData jsonAsmdef = AsmdefJsonData.ParseAssemblyDefinitionAsset(possibleAsmdef);
            if (jsonAsmdef == null)
            {
                ShowErrorDialog(CloudCodeSetupError.ModuleAsmdefCorrupted);
                return false;
            }

            // Verify if the Asmdef is a Cloud Code Associated one.
            var allCloudCodeModules = CloudCodeAuthoringServices.Instance.GetService
                <CloudCodeModuleCollection>().ToList();
            foreach (var cloudCodeModule in allCloudCodeModules)
            {
                if (cloudCodeModule.CloudAssemblyDefinition == null ||
                    cloudCodeModule.ClientAssemblyDefinition == null)
                {
                    Debug.LogWarning($"Encountered Corrupted Client or Cloud Assembly definition! " +
                        $"Cloud Code Module: {cloudCodeModule.name}");
                    continue;
                }

                if (jsonAsmdef.HasNameThatMatches(cloudCodeModule.CloudAssemblyDefinition))
                {
                    foundModule = cloudCodeModule;
                    return true;
                }

                if (jsonAsmdef.HasNameThatMatches(cloudCodeModule.ClientAssemblyDefinition))
                {
                    ShowErrorDialog(CloudCodeSetupError.ScriptAddedInClientDir);
                    return false;
                }
            }

            // If we have reached this point, the Asmdef Is not a Cloud Code one, prompt user to create new module.
            ShowErrorDialog(CloudCodeSetupError.AsmdefNotPartOfModule);
            return false;
        }

        bool ModuleHasValidAsmdefFiles(CloudCodeModule module)
        {
            var serverPath = AssetDatabase.GetAssetPath(module.CloudAssemblyDefinition);
            var clientPath = AssetDatabase.GetAssetPath(module.ClientAssemblyDefinition);
            if (string.IsNullOrEmpty(clientPath) || !File.Exists(clientPath))
            {
                ShowErrorDialog(CloudCodeSetupError.ClientAsmdefMisconfigured);
                return false;
            }

            if (string.IsNullOrEmpty(serverPath) || !File.Exists(serverPath))
            {
                ShowErrorDialog(CloudCodeSetupError.ServerAsmdefMisconfigured);
                return false;
            }

            AsmdefJsonData jsonAsmdefClient = AsmdefJsonData.ParseAssemblyDefinitionAsset(module.ClientAssemblyDefinition);
            if (jsonAsmdefClient == null)
            {
                ShowErrorDialog(CloudCodeSetupError.ModuleAsmdefCorrupted);
                return false;
            }
            if (jsonAsmdefClient.references == null)
            {
                ShowErrorDialog(CloudCodeSetupError.ClientAsmdefMisconfigured);
                return false;
            }

            AsmdefJsonData jsonAsmdefServer = AsmdefJsonData.ParseAssemblyDefinitionAsset(module.CloudAssemblyDefinition);
            if (jsonAsmdefServer == null)
            {
                ShowErrorDialog(CloudCodeSetupError.ModuleAsmdefCorrupted);
                return false;
            }
            if (jsonAsmdefServer.references == null)
            {
                ShowErrorDialog(CloudCodeSetupError.ServerAsmdefMisconfigured);
                return false;
            }

            // Server Asmdef must be Editor Only and have correct API Refs
            // TODO - Ensure the server and Client has Source Gen reference
            var includedPlatforms = jsonAsmdefServer.includePlatforms;
            var editorOnly = includedPlatforms.Length == 1 && includedPlatforms.Contains("Editor");
            var noEngineRefsAndEditorOnly = jsonAsmdefServer.noEngineReferences && editorOnly;
            if (!AsmdefHasRequiredCoreApiRef(jsonAsmdefServer) || !noEngineRefsAndEditorOnly || jsonAsmdefServer.autoReferenced)
            {
                ShowErrorDialog(CloudCodeSetupError.ServerAsmdefMisconfigured);
                return false;
            }

            // Ensure the Client Asmdef has a reference to the server one.
            if (!jsonAsmdefClient.HasAssemblyReferenceAtPath(serverPath))
            {
                ShowErrorDialog(CloudCodeSetupError.ClientAsmdefMisconfigured);
                return false;
            }
            return true;
        }

        CreatedModuleScripts CreateClientAndServerScriptsOnly(
            CloudCodeModule foundModule, string editActionScriptName)
        {
            // Else, a valid Asmdef and module file exist, create a script at the Server Assembly.
            var serverAsmdefPath = AssetDatabase.GetAssetPath(foundModule.CloudAssemblyDefinition);
            var clientAsmdefPath = AssetDatabase.GetAssetPath(foundModule.ClientAssemblyDefinition);
            var serverDirectory = Path.GetDirectoryName(serverAsmdefPath);
            var clientDirectory = Path.GetDirectoryName(clientAsmdefPath);

            string createdServerPath = null;
            string createdClientPath = null;
            var writtenFiles = new List<string>();
            try
            {
                // Create the Scripts
                var fullAssetPathCloud = PathUtils.Join(serverDirectory, $"{editActionScriptName}.cs");
                var sanitizedNameCloud = GetUniqueSanitizedName(fullAssetPathCloud, ".cs");

                var fullAssetPathClient = PathUtils.Join(clientDirectory, $"{sanitizedNameCloud}Client.cs");
                var sanitizedNameClient = GetUniqueSanitizedName(fullAssetPathClient, ".cs");

                AsmdefJsonData cloudJsonAsmdef =
                    AsmdefJsonData.ParseAssemblyDefinitionAsset(foundModule.CloudAssemblyDefinition);
                if (cloudJsonAsmdef == null || string.IsNullOrEmpty(cloudJsonAsmdef.name))
                    throw new Exception(CloudCodeSetupMessages.Get(CloudCodeSetupError.ModuleAsmdefCorrupted).Body);
                var sanitizedNamespace = NamespaceSanitizer.Sanitize(cloudJsonAsmdef.name);

                createdServerPath = CreateCloudCodeScript(serverDirectory, false, k_CloudCodeClientTemplateName,
                    k_CloudCodeCloudTemplateName, sanitizedNameClient, sanitizedNameCloud, sanitizedNamespace, writtenFiles);
                createdClientPath = CreateCloudCodeScript(clientDirectory, true, k_CloudCodeClientTemplateName,
                    k_CloudCodeCloudTemplateName, sanitizedNameClient, sanitizedNameCloud, sanitizedNamespace, writtenFiles);
            }
            catch (Exception e)
            {
                Debug.LogError($"An error occurred while creating a Cloud Code Script {e.Message}");

                // Attempt rollback, ensure none of the assets created persist.
                foreach (var path in writtenFiles)
                    DeleteWithMeta(path);

                CloudCodeAuthoringServices.Instance.GetService<CloudModuleCreationAnalytics>()
                    .SendCloudCodeScriptAddedEvent(
                        ModuleType.CloudCodeModule,
                        AnalyticsErrorCode.FromException(e),
                        AnalyticsErrorData.FromException(e));
                throw;
            }
            finally
            {
                AssetDatabase.SaveAssets();
                AssetDatabase.Refresh();
            }

            CloudCodeAuthoringServices.Instance.GetService<CloudModuleCreationAnalytics>().SendCloudCodeScriptAddedEvent(ModuleType.CloudCodeModule);

            return new CreatedModuleScripts(createdServerPath, createdClientPath);
        }

        bool AsmdefHasRequiredCoreApiRef(AsmdefJsonData jsonAsmdef)
        {
            return jsonAsmdef.HasAssemblyReferenceAtPath(k_CloudCodeAssemblyApisPath) &&
                jsonAsmdef.HasAssemblyReferenceAtPath(k_CloudCodeAssemblyCorePath);
        }

        void ShowErrorDialog(CloudCodeSetupError error)
        {
            ShowErrorDialog(CloudCodeSetupMessages.Get(error));
        }

        protected virtual void ShowErrorDialog(CloudCodeSetupMessage message)
        {
            CloudCodeDialogWindow.Show(
                CloudCodeSetupMessages.WindowTitle,
                message.Title,
                message.Body,
                documentationUrl: message.DocumentationUrl);
        }

        bool AssemblyNameConflicts(string assemblyName, out string existingAsmdefPath, out string existingAssemblyName)
        {
            existingAsmdefPath = null;
            existingAssemblyName = null;
            if (string.IsNullOrEmpty(assemblyName))
                return false;

            // A full Asmdef query is needed as internal name conflicts are compared
            // against its name, not Asset Name.
            var guids = AssetDatabase.FindAssets("t:AssemblyDefinitionAsset");
            foreach (var guid in guids)
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                var asmdef = AsmdefJsonData.DeserializeFromPath(path);
                // Assembly file names collide case-insensitively in Library/ScriptAssemblies on macOS and Windows.
                if (asmdef != null && string.Equals(asmdef.name, assemblyName, StringComparison.OrdinalIgnoreCase))
                {
                    existingAsmdefPath = path;
                    existingAssemblyName = asmdef.name;
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>The cloud and client script paths a module authoring flow wrote.</summary>
    internal record CreatedModuleScripts
    {
        // Get-only rather than positional/init: this assembly has no IsExternalInit shim, so an init
        // accessor does not compile against the Editor's netstandard profile.
        public string CloudScript { get; }
        public string ClientScript { get; }

        public CreatedModuleScripts(string cloudScript, string clientScript)
        {
            CloudScript = cloudScript;
            ClientScript = clientScript;
        }
    }
}
#endif
