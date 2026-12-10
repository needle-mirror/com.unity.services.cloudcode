#if UNITY_6000_3_OR_NEWER
using System.Linq;
using UnityEditor;
using UnityEditor.Overlays;
using UnityEngine;

namespace Unity.Services.CloudCode.Authoring.Editor.Modules.UI
{
    static class CloudCodeToolbarButton
    {
        internal const string k_OverlayId = "Services/Cloud Code";

        // MainToolbarWindow is internal to the Editor, so it can only be found by its type name.
        const string k_MainToolbarWindowTypeName = "MainToolbarWindow";

        internal static bool TryGetOverlay(out Overlay overlay)
        {
            overlay = null;
            var window = Resources.FindObjectsOfTypeAll<EditorWindow>()
                .FirstOrDefault(w => w.GetType().Name == k_MainToolbarWindowTypeName);
            return window != null && window.TryGetOverlay(k_OverlayId, out overlay);
        }
    }
}
#endif
