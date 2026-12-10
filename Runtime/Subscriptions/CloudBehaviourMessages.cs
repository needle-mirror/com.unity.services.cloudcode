using System;

namespace Unity.Services.CloudCode.Subscriptions
{
    /// <summary>
    /// The reserved push message type prefix of Cloud Behaviours. The source generator compiles this file too.
    /// </summary>
    internal static class CloudBehaviourMessages
    {
        internal const string k_TypePrefix = "cloudbehaviour:";

        internal static bool IsBehaviourMessageType(string messageType)
        {
            return messageType != null && messageType.StartsWith(k_TypePrefix, StringComparison.Ordinal);
        }
    }
}
