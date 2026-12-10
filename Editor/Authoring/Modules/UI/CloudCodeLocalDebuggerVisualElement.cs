#if UNITY_6000_3_OR_NEWER
using System;
using System.IO;
using Unity.Services.CloudCode.Authoring.Editor.Debugger;
using UnityEditor;
using UnityEditor.Overlays;
// Required for older unity versions.
// ReSharper disable once RedundantUsingDirective
using UnityEditor.UIElements;
// Required for older unity versions.
// ReSharper disable once RedundantUsingDirective
using UnityEngine;
using UnityEngine.UIElements;
using LocalCloudCodeServerStatus =
        Unity.Services.CloudCode.Authoring.Editor.Debugger.ICloudCodeLocalServer.LocalCloudCodeServerStatus;

namespace Unity.Services.CloudCode.Authoring.Editor.Modules.UI
{
    class CloudCodeLocalDebuggerVisualElement : VisualElement
    {
        static readonly string k_Uxml =
            Path.Combine(
                CloudCodePackage.EditorPath,
                "Authoring", "Modules", "UI",
                "Assets", "CloudCodeLocalDebuggerProjectSettings.uxml");

        static readonly string k_Uss =
            Path.Combine(CloudCodePackage.EditorPath,
                "Authoring", "Modules", "UI",
                "Assets", "CloudCodeLocalDebuggerProjectSettings.uss");

        static readonly string k_FoldoutText = L10n.Tr("Local Debugging");
        static readonly string k_FoldoutTooltip = L10n.Tr("A local server with debug capabilities to allow for stepping through debugging of your code modules.");
        static readonly string k_HelpBoxText = L10n.Tr("To use the local Cloud Code server, open the More (\u22ee) menu in the top toolbar and enable Cloud Code from the Services submenu.");
        static readonly string k_HelpBoxWithButtonText = L10n.Tr("The Cloud Code button is hidden from the main toolbar. Show it to start and stop the local Cloud Code server.");
        internal const string k_ShowInToolbarButtonUssClassName = "debugger-show-in-toolbar-btn";
        const string k_HiddenUssClassName = "debugger-hidden";
        static readonly string k_ShowInToolbarText = L10n.Tr("Show in Toolbar");
        static readonly string k_ShowInToolbarTooltip = L10n.Tr("Adds the Cloud Code button back to the main toolbar.");
        static readonly string k_HelpBoxServerRunningText = L10n.Tr("These settings cannot be modified while the local Cloud Code server is running. Stop the server to edit them.");

        HelpBox DebuggerStartHelpBox { get; }
        Foldout Foldout { get; }

        LocalCloudCodeServerStatus m_ServerStatus = LocalCloudCodeServerStatus.Idle;
        Overlay m_ToolbarOverlay;
        Button ShowInToolbarButton { get; }

        // TODO: MTT-13967 Temporary Code. Revisit once Design has finished Experimental pass.
        public CloudCodeLocalDebuggerVisualElement()
        {
            var containerAsset = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(k_Uxml);
            if (containerAsset != null)
            {
                var containerUI = containerAsset.CloneTree().contentContainer;

                var styleSheet = AssetDatabase.LoadAssetAtPath<StyleSheet>(k_Uss);
                if (styleSheet != null)
                {
                    containerUI.styleSheets.Add(styleSheet);
                }
                else
                {
                    throw new Exception("Asset not found: " + k_Uss);
                }

                var sp = CloudCodeLocalServerSettings.GetOrCreate();
                var inspectorElement = new InspectorElement(sp);

                Foldout = containerUI.Q<Foldout>("debugger-foldout");
                Foldout.tooltip = k_FoldoutTooltip;
                Foldout.text = k_FoldoutText;
                Foldout.Insert(0, inspectorElement);

                DebuggerStartHelpBox = containerUI.Q<HelpBox>("debugger-start-help-box");
                DebuggerStartHelpBox.text = k_HelpBoxText;

                ShowInToolbarButton = new Button(ShowToolbarOverlay)
                {
                    text = k_ShowInToolbarText,
                    tooltip = k_ShowInToolbarTooltip
                };
                ShowInToolbarButton.AddToClassList(k_ShowInToolbarButtonUssClassName);
#if UNITY_6000_5_OR_NEWER
                // The top container holds the icon and text, so the button sits on the same line.
                var helpBoxTopRow = DebuggerStartHelpBox.Q(className: HelpBox.topContainerUssClassName) ?? DebuggerStartHelpBox;
                helpBoxTopRow.Add(ShowInToolbarButton);
#else
                DebuggerStartHelpBox.Add(ShowInToolbarButton);
#endif

                Add(containerUI);

                RegisterCallback<AttachToPanelEvent>(_ => WatchToolbarButton());
                RegisterCallback<DetachFromPanelEvent>(_ => UnwatchToolbarButton());

                var localServer = CloudCodeAuthoringServices.Instance.GetService<ICloudCodeLocalServer>();
                if (localServer != null)
                {
                    localServer.OnServerStatusChanged += OnServerStatusChanged;
                    UpdateHelpBox(localServer.GetCurrentServerStatus());
                }
            }
            else
            {
                throw new Exception("Asset not found: " + k_Uxml);
            }
        }

        void OnServerStatusChanged(object sender, LocalCloudCodeServerStatus status)
        {
            UpdateHelpBox(status);
        }

        // The overlay is looked up on every attach because the toolbar window can be recreated, such as on a layout change.
        void WatchToolbarButton()
        {
            UnwatchToolbarButton();
            if (CloudCodeToolbarButton.TryGetOverlay(out var overlay))
            {
                m_ToolbarOverlay = overlay;
                m_ToolbarOverlay.displayedChanged += OnToolbarButtonDisplayedChanged;
            }

            UpdateHelpBox(m_ServerStatus);
        }

        void UnwatchToolbarButton()
        {
            if (m_ToolbarOverlay == null)
                return;

            m_ToolbarOverlay.displayedChanged -= OnToolbarButtonDisplayedChanged;
            m_ToolbarOverlay = null;
        }

        void ShowToolbarOverlay()
        {
            if (m_ToolbarOverlay != null)
                m_ToolbarOverlay.displayed = true;
        }

        void OnToolbarButtonDisplayedChanged(bool displayed)
        {
            UpdateHelpBox(m_ServerStatus);
        }

        internal static bool ShowsHelpBox(LocalCloudCodeServerStatus status, bool toolbarButtonShown)
        {
            return status != LocalCloudCodeServerStatus.Idle || !toolbarButtonShown;
        }

        void UpdateHelpBox(LocalCloudCodeServerStatus status)
        {
            m_ServerStatus = status;
            if (DebuggerStartHelpBox == null)
                return;

            // A toolbar button that can't be found counts as hidden, so the hint still shows.
            var toolbarButtonShown = m_ToolbarOverlay != null && m_ToolbarOverlay.displayed;
            DebuggerStartHelpBox.EnableInClassList(k_HiddenUssClassName, !ShowsHelpBox(status, toolbarButtonShown));

            switch (status)
            {
                case LocalCloudCodeServerStatus.Idle:
                    DebuggerStartHelpBox.text = m_ToolbarOverlay != null ? k_HelpBoxWithButtonText : k_HelpBoxText;
                    DebuggerStartHelpBox.messageType = HelpBoxMessageType.Warning;
                    ShowInToolbarButton.EnableInClassList(k_HiddenUssClassName, m_ToolbarOverlay == null);
                    break;
                default:
                    DebuggerStartHelpBox.text = k_HelpBoxServerRunningText;
                    DebuggerStartHelpBox.messageType = HelpBoxMessageType.Info;
                    ShowInToolbarButton.EnableInClassList(k_HiddenUssClassName, true);
                    break;
            }
        }
    }
}
#endif
