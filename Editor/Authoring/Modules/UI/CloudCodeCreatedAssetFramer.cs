#if UNITY_6000_7_OR_NEWER
using UnityEditor;
using UnityEngine;

namespace Unity.Services.CloudCode.Authoring.Editor.Modules.UI
{
    static class CloudCodeCreatedAssetFramer
    {
        internal const string k_PendingPathKey = "Unity.Services.CloudCode.CreatedAssetFramer.PendingPath";

        // Module creation writes asmdefs, which queues a recompile + domain reload. Defer framing to
        // the next editor tick: it runs before the reload and moves the Project window to the new
        // script's folder, which the reload then restores. Framing inline (mid-import) doesn't stick.
        internal static void FrameAfterReload(string assetPath)
        {
            if (string.IsNullOrEmpty(assetPath))
                return;

            // SessionState outlives a domain reload that discards the delayCall before it runs.
            SessionState.SetString(k_PendingPathKey, assetPath);
            EditorApplication.delayCall += FramePending;
        }

        // Runs after every domain reload, so a delayCall that the reload discarded is queued again.
        [InitializeOnLoadMethod]
        static void QueuePendingFrame() => EditorApplication.delayCall += FramePending;

        internal static void FramePending()
        {
            var assetPath = SessionState.GetString(k_PendingPathKey, string.Empty);
            if (string.IsNullOrEmpty(assetPath))
                return;

            SessionState.EraseString(k_PendingPathKey);
            Frame(assetPath);
        }

        internal static void Frame(string assetPath)
        {
            var asset = AssetDatabase.LoadAssetAtPath<Object>(assetPath);
            if (asset == null)
                return;

            Selection.activeObject = asset;
            EditorUtility.FocusProjectWindow();
            EditorGUIUtility.PingObject(asset);
        }
    }
}
#endif
