using Unity.Services.CloudCode.Authoring.Editor.Scripts;
using UnityEditor.AssetImporters;
using UnityEngine;

namespace Unity.Services.CloudCode.Authoring.Editor.Parameters.UI
{
    class CloudCodeImporterAttribute : ScriptedImporterAttribute
    {
        // Bump the version whenever the import output changes, so existing scripts reimport.
        public CloudCodeImporterAttribute()
            : base(2, CloudCodeFileExtensions.SupportedExtensions(Application.unityVersion))
        {
        }
    }
}
