using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Unity.Services.CloudCode.Authoring.Editor.Core.Model;
using Unity.Services.CloudCode.Authoring.Editor.Projects;
using Unity.Services.CloudCode.Authoring.Editor.Projects.Exceptions;
using Unity.Services.CloudCode.Authoring.Editor.Projects.Settings;
using Unity.Services.CloudCode.Authoring.Editor.Scripts;
using Unity.Services.CloudCode.Editor.Shared.Infrastructure.Threading;
using Unity.Services.DeploymentApi.Editor;
using UnityEditor.AssetImporters;
using UnityEngine;

namespace Unity.Services.CloudCode.Authoring.Editor.Parameters.UI
{
    [CloudCodeImporter]
    [HelpURL("https://docs.unity.com/en-us/cloud-code/scripts/how-to-guides/write-scripts/unity-editor")]
    class CloudCodeScriptImporter : ScriptedImporter
    {
        static readonly string k_FailedToLoadParametersMsg = "Failed to load in-script parameters.";

        const string k_JsScriptAssetIdentifier = "JsScript";

        public List<CloudCodeParameter> Parameters;
        public ParameterSource Source;

        static void AddFailedToLoadParametersState(Script script, string errorDetail)
        {
            var containFailedToLoadParameters = script.States != null &&
                script.States.Any(state => state.Description == k_FailedToLoadParametersMsg);

            if (containFailedToLoadParameters)
            {
                return;
            }

            var failedToLoadAssetState = new AssetState(k_FailedToLoadParametersMsg, errorDetail, SeverityLevel.Error);
            script.States?.Add(failedToLoadAssetState);
        }

        public static void RemoveFailedToLoadParametersState(Script script)
        {
            var state = script.States.FirstOrDefault(state => state.Description == k_FailedToLoadParametersMsg);
            script.States.Remove(state);
        }

        public override void OnImportAsset(AssetImportContext ctx)
        {
            var jsScript = CloudCodeAuthoringServices.Instance.GetService<ObservableCloudCodeScripts>()
                .GetOrCreateInstance(ctx.assetPath);
            jsScript.Model.Parameters = Parameters?.ToList() ?? new List<CloudCodeParameter>();
            Source = ParameterSource.Editor;

            var path = ctx.assetPath; //getter must be called on the main thread
            jsScript.name = jsScript.Model.Name.GetNameWithoutExtension();
            ctx.AddObjectToAsset(k_JsScriptAssetIdentifier, jsScript);
            ctx.SetMainObject(jsScript);
            RemoveFailedToLoadParametersState(jsScript.Model);

            var isProjectInitialized = CloudCodeProject.IsInitialized();
            if (!isProjectInitialized && !CanDeclareInScriptParameters(File.ReadAllText(path)))
                return;

            ctx.DependsOnCustomDependency(CloudCodePreferences.k_NodeJsPathDependency);

            var loader = CloudCodeAuthoringServices.Instance.GetService<IInScriptParameters>();
            LoadInScriptParameters(loader, path, jsScript, isProjectInitialized);
        }

        // In-script parameters are read from module.exports, so a file that never mentions exports, such as a browser
        // script, can't declare any and isn't run through Node.js.
        internal static bool CanDeclareInScriptParameters(string source)
        {
            return source.Contains("exports", StringComparison.Ordinal);
        }

        // this must be synchronous: every data change outside of the time life of the OnImportAsset is useless
        void LoadInScriptParameters(IInScriptParameters loader, string path, CloudCodeScript jsScript, bool isProjectInitialized)
        {
            var inScriptParams = ReadInScriptParameters(loader, path, jsScript.Model, isProjectInitialized, InScriptParameters.k_Timeout);
            if (inScriptParams == null)
                return;

            Parameters = inScriptParams;
            Source = ParameterSource.InScript;
            jsScript.Model.Parameters = Parameters.ToList();
        }

        // Null when the script declares no in-script parameters or they can't be read.
        internal static List<CloudCodeParameter> ReadInScriptParameters(
            IInScriptParameters loader, string path, Script model, bool isProjectInitialized, TimeSpan timeout)
        {
            using var cancellation = new CancellationTokenSource(timeout);
            try
            {
                return Sync.RunInBackgroundThread(() => loader.GetParametersFromPath(path, cancellation.Token)).Result;
            }
            // Without a JS project, Node.js may not be set up and any .js file is imported, so one that Node.js can't find or
            // run keeps its Inspector parameters without an error. The pre-deploy validator reads them again at deploy.
            catch (Exception e) when (!isProjectInitialized
                && (e.InnerException is NpmNotFoundException || e.InnerException is NpmCommandFailedException))
            {
                return null;
            }
            catch (Exception e) when (e.InnerException is OperationCanceledException)
            {
                AddFailedToLoadParametersState(model, InScriptParameters.TimeoutMessage(timeout));
                return null;
            }
            catch (Exception e)
            {
                AddFailedToLoadParametersState(model, e.InnerException?.Message);
                return null;
            }
        }
    }
}
