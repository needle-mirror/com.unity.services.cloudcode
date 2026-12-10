namespace Unity.Services.CloudBehaviours
{
    /// <summary>
    /// The wire contract of a Cloud Behaviour push, shared by the code that writes it (<see cref="CloudBehaviour"/> and the
    /// generated pushes) and the generated client that reads it. This file is compiled into the developer's module and into the
    /// source generator, so it must stay free of dependencies.
    /// </summary>
    static class CloudBehaviourPushContract
    {
        /// <summary>The JSON members every push is wrapped in.</summary>
        internal const string k_ScopeMember = "scope";
        internal const string k_ScopeTypeMember = "type";
        internal const string k_ScopeIdMember = "id";
        internal const string k_BehaviourMember = "behaviour";
        internal const string k_DataMember = "data";

        /// <summary>The longest message type, in UTF-8 bytes, the push service accepts.</summary>
        internal const int k_MaxMessageTypeBytes = 128;
    }
}
