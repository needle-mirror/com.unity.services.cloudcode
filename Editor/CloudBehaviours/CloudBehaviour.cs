using System.Threading.Tasks;

#if UNITY_EDITOR
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Unity.Services.CloudCode.Apis;
using Unity.Services.CloudCode.Core;
#endif

namespace Unity.Services.CloudBehaviours
{
    /// <summary>
    /// Base class for Cloud Code module classes.
    /// </summary>
    public abstract class CloudBehaviour
    {
#if UNITY_EDITOR
        /// <summary>
        /// Writes to Cloud Code's logs, which you can view in the Unity Dashboard. The framework sets it right after the
        /// behaviour is constructed, so it's null in the constructor and in field initializers.
        /// </summary>
        [CloudCodeIgnoreProperty]
        public ILogger Logger { get; internal set; }
        /// <summary>
        /// The endpoint call being handled: its project and environment, the calling player, and the scope.
        /// The framework sets it at the start of each call, so it's null in the constructor and in field initializers.
        /// </summary>
        /// <remarks>
        /// The Unity Gaming Services clients in <c>Unity.Services.CloudCode.Apis</c> take it as their first argument.
        /// </remarks>
        [CloudCodeIgnoreProperty]
        public IExecutionContext Context { get; internal set; }
        /// <summary>
        /// The push client that sends messages to players, for example through <c>SendPlayerMessageAsync</c>.
        /// The framework sets it before each endpoint call; it cannot be set from user code.
        /// </summary>
        [CloudCodeIgnoreProperty]
        public IPushClient PushClient { get; internal set; }
        /// <summary>
        /// Pushes this behaviour's synced state to the players in its scope. Call <see cref="SynchronizeAsync"/> rather
        /// than using it directly. The framework sets this property right after the behaviour is constructed, so it's
        /// null in the constructor and in field initializers.
        /// </summary>
        [CloudCodeIgnoreProperty]
        public ICloudSynchronizer Synchronizer { get; internal set; }

        [CloudCodeIgnoreProperty]
        internal string CustomMessagePrefix { get; set; }
        [CloudCodeIgnoreProperty]
        internal string ScopeType { get; set; }
        [CloudCodeIgnoreProperty]
        internal string BehaviourId { get; set; }

        /// <summary>
        /// Whether this call pushes the changed state to the players in the scope when it returns.
        /// </summary>
        /// <remarks>
        /// After an endpoint, a member is pushed only if what it would receive (synced fields and <c>[SyncView]</c> projections)
        /// changed or an event was raised, so a read-only endpoint pushes nothing. This builds each member's payload before and after every call,
        /// including one that turns it off, one extra serialization per member. <c>SynchronizeAsync</c> pushes to every member.
        /// A client that may have missed a push can recover the current state with <c>FetchStateAsync()</c> on its generated client.
        /// Each member's push carries its full synced state, including <c>[SyncView]</c> projections, in one message. The whole
        /// message, including a small envelope naming the scope and behaviour, can be at most 51,200 bytes (50 KiB) of UTF-8;
        /// a larger one isn't delivered.
        /// A push that fails during this automatic synchronization, including one that's too large, is logged as an error rather than thrown.
        /// A synced member that throws before the call is logged as a warning and every member is pushed after it; a <c>[SyncView]</c> that throws is logged and only its member is pushed. Neither is pushed if the call turns it off.
        /// Every endpoint call starts with it set to true, and it isn't saved with the behaviour's state, so setting it
        /// to false silences only the call that set it. A call pushes only what changed during it, so setting it back to true
        /// in a later call doesn't push what a silenced call changed; call <c>SynchronizeAsync</c> to deliver that.
        /// </remarks>
        [CloudCodeIgnoreProperty]
        public bool AutoSynchronize { get; set; } = true;

        /// <summary>
        /// Sends a push message to every session member, or for a player scope to its owner.
        /// </summary>
        /// <param name="messageType">The message type</param>
        /// <param name="message">The message object which will be serialized to json</param>
        /// <returns></returns>
        /// <remarks>
        /// The message is delivered only to clients of this behaviour that are bound to this scope, through their generated
        /// client's <c>MessageReceived</c> event, with <c>MessageType</c> set to <paramref name="messageType"/> as passed here
        /// and <c>Message</c> set to exactly the JSON <c>JsonConvert.SerializeObject</c> produced for
        /// <paramref name="message"/>, including any <c>JsonConvert.DefaultSettings</c> your module sets. It isn't
        /// delivered to a game's own message subscriptions or to other behaviours' clients.
        /// The pushed message is wrapped in a small envelope naming the scope and behaviour (about 100 bytes) that carries
        /// the payload JSON as an escaped string, so each quote and backslash in it takes two bytes. The whole message
        /// (envelope plus escaped payload) can be at most 51,200 bytes (50 KiB) of UTF-8. The push service rejects a larger
        /// one, which throws <see cref="CloudBehaviourException"/>.
        /// The push service also limits the pushed message type to 128 bytes. It is <paramref name="messageType"/> after the
        /// prefix <c>cloudbehaviour:{Behaviour}.custom.</c>, so <paramref name="messageType"/> can be at most 128 bytes minus
        /// that prefix: 105 minus the length of the behaviour's class name, in UTF-8 bytes.
        /// </remarks>
        /// <exception cref="System.ArgumentException">
        /// The pushed message type is longer than 128 bytes of UTF-8. Nothing is sent.
        /// </exception>
        /// <exception cref="System.InvalidOperationException">
        /// The behaviour wasn't created by its generated Cloud Behaviour system, for example it was constructed directly in a unit test. Nothing is sent.
        /// </exception>
        /// <exception cref="CloudBehaviourException">
        /// A push to one or more players failed. Every recipient is tried first, so the others received the message. If it
        /// isn't caught, the call fails and its state changes are discarded.
        /// </exception>
        public async Task SendMessageAsync(string messageType, object message)
        {
            // The generated Cloud Behaviour system supplies these when it creates the behaviour; without them there is no prefix to send under.
            if (CustomMessagePrefix == null)
            {
                throw new System.InvalidOperationException("SendMessageAsync can only be called on a behaviour created by its generated Cloud Behaviour system, not one constructed directly, for example in a unit test.");
            }

            var pushedType = CustomMessagePrefix + messageType;
            var typeBytes = System.Text.Encoding.UTF8.GetByteCount(pushedType);
            if (typeBytes > CloudBehaviourPushContract.k_MaxMessageTypeBytes)
            {
                var prefixBytes = System.Text.Encoding.UTF8.GetByteCount(CustomMessagePrefix);
                throw new System.ArgumentException(
                    $"The pushed message type is {typeBytes} bytes, over the push service's limit of {CloudBehaviourPushContract.k_MaxMessageTypeBytes}. "
                    + $"This behaviour's prefix '{CustomMessagePrefix}' takes {prefixBytes} bytes, leaving {CloudBehaviourPushContract.k_MaxMessageTypeBytes - prefixBytes} bytes for messageType.",
                    nameof(messageType));
            }

            // The payload travels as a JSON string so the client passes it on verbatim; as an object, the client would reshape
            // dates, decimals and depth. The envelope ignores JsonConvert.DefaultSettings so they can't drop its members.
            var payload = SerializeEnvelope(JsonConvert.SerializeObject(message));
            var failures = new Dictionary<string, string>();
            foreach (var player in PushRecipients())
            {
                try
                {
                    var reply = await PushClient.SendPlayerMessageAsync(Context, payload, pushedType, player);
                    if (!string.IsNullOrEmpty(reply?.Error))
                    {
                        failures[player] = reply.Error;
                    }
                }
                catch (System.Exception e)
                {
                    failures[player] = $"{e.GetType().Name}: {e.Message}";
                }
            }

            if (failures.Count > 0)
            {
                throw new CloudBehaviourException(pushedType, failures);
            }
        }

        // A JsonTextWriter never consults JsonConvert.DefaultSettings, so a module's settings can't rename or drop the envelope's members.
        string SerializeEnvelope(string dataJson)
        {
            using (var stringWriter = new System.IO.StringWriter(System.Globalization.CultureInfo.InvariantCulture))
            {
                using (var writer = new JsonTextWriter(stringWriter) { Formatting = Formatting.None })
                {
                    writer.WriteStartObject();
                    writer.WritePropertyName(CloudBehaviourPushContract.k_ScopeMember);
                    writer.WriteStartObject();
                    writer.WritePropertyName(CloudBehaviourPushContract.k_ScopeTypeMember);
                    writer.WriteValue(ScopeType);
                    writer.WritePropertyName(CloudBehaviourPushContract.k_ScopeIdMember);
                    writer.WriteValue(Context?.ScopeId);
                    writer.WriteEndObject();
                    writer.WritePropertyName(CloudBehaviourPushContract.k_BehaviourMember);
                    writer.WriteValue(BehaviourId);
                    writer.WritePropertyName(CloudBehaviourPushContract.k_DataMember);
                    writer.WriteValue(dataJson);
                    writer.WriteEndObject();
                }
                return stringWriter.ToString();
            }
        }

        // A player scope's only client is its owner, whose player ID is the ScopeId.
        IReadOnlyList<string> PushRecipients()
        {
            var players = Context?.Session?.PlayerIds;
            if (players != null)
            {
                // Each player is pushed to once.
                return players.Distinct().ToList();
            }

            var player = IsPlayerScoped() ? Context?.ScopeId : Context?.PlayerId;
            return player != null ? new[] { player } : System.Array.Empty<string>();
        }

        bool IsPlayerScoped() => GetType().GetCustomAttribute<StateScopeAttribute>()?.StateScope == Scope.Player;

        /// <summary>
        /// Sends a push message to all players in the scope to synchronize the values.
        /// Use when disabling AutoSynchronize for manual control.
        /// </summary>
        /// <returns>The task for the synchronization</returns>
        /// <exception cref="CloudBehaviourException">
        /// A push to one or more players failed, or, for a behaviour that publishes to its scope's channel, the push to
        /// the scope failed and <see cref="CloudBehaviourException.FailedRecipients"/> holds the session ID. Every recipient is
        /// tried first, so the others received the new state. If
        /// it's caught and <see cref="AutoSynchronize"/> is on, the automatic synchronization at the end of the call tries
        /// the failed players again. If it isn't caught, the call fails and its state changes are discarded, while the
        /// players who received it keep it.
        /// </exception>
        public Task SynchronizeAsync()
        {
            return Synchronizer?.SynchronizeAsync()
                ?? throw new System.InvalidOperationException(
                "No ICloudSynchronizer is attached to this behaviour. "
                + "This is required for notification of changes to synchronized values.");
        }

#endif
    }

#if UNITY_EDITOR
    /// <summary>
    /// Attaches the framework services to a <see cref="CloudBehaviour"/>.
    /// </summary>
    /// <remarks>
    /// Supports generated code only and is not part of the public API: its shape can change in any release.
    /// </remarks>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static class CloudBehaviourServices
    {
        /// <summary>Sets <see cref="CloudBehaviour.Logger"/>.</summary>
        /// <param name="behaviour">The behaviour to update.</param>
        /// <param name="logger">The logger.</param>
        public static void SetLogger(CloudBehaviour behaviour, ILogger logger) => behaviour.Logger = logger;

        /// <summary>Sets <see cref="CloudBehaviour.Context"/>.</summary>
        /// <param name="behaviour">The behaviour to update.</param>
        /// <param name="context">The current execution context.</param>
        public static void SetContext(CloudBehaviour behaviour, IExecutionContext context) => behaviour.Context = context;

        /// <summary>Sets <see cref="CloudBehaviour.PushClient"/>.</summary>
        /// <param name="behaviour">The behaviour to update.</param>
        /// <param name="pushClient">The push client.</param>
        public static void SetPushClient(CloudBehaviour behaviour, IPushClient pushClient) => behaviour.PushClient = pushClient;

        /// <summary>Sets what <see cref="CloudBehaviour.SendMessageAsync"/> needs to type and wrap its messages.</summary>
        /// <param name="behaviour">The behaviour to update.</param>
        /// <param name="customMessagePrefix">The prefix put before the developer's message type.</param>
        /// <param name="scopeType">The type of the behaviour's scope, as the generated pushes name it.</param>
        /// <param name="behaviourId">The behaviour's identity, as the generated pushes name it.</param>
        public static void SetMessageEnvelope(CloudBehaviour behaviour, string customMessagePrefix, string scopeType, string behaviourId)
        {
            behaviour.CustomMessagePrefix = customMessagePrefix;
            behaviour.ScopeType = scopeType;
            behaviour.BehaviourId = behaviourId;
        }

        /// <summary>Sets <see cref="CloudBehaviour.Synchronizer"/>.</summary>
        /// <param name="behaviour">The behaviour to update.</param>
        /// <param name="synchronizer">The synchronizer.</param>
        public static void SetSynchronizer(CloudBehaviour behaviour, ICloudSynchronizer synchronizer) => behaviour.Synchronizer = synchronizer;
    }

    /// <summary>
    /// Identifies what went wrong when a <see cref="CloudBehaviourException"/> is thrown, so module code can handle
    /// each kind of failure differently.
    /// </summary>
    public enum CloudBehaviourExceptionReason
    {
        /// <summary>Unknown</summary>
        Unknown = 0,

        /// <summary>
        /// A push from <see cref="CloudBehaviour.SendMessageAsync"/> or <see cref="CloudBehaviour.SynchronizeAsync"/>
        /// failed for one or more recipients. <see cref="CloudBehaviourException.FailedRecipients"/> lists them.
        /// </summary>
        PushFailed = 1
    }

    /// <summary>
    /// Thrown to module code when a Cloud Behaviour operation fails, such as a push from
    /// <see cref="CloudBehaviour.SendMessageAsync"/> or <see cref="CloudBehaviour.SynchronizeAsync"/>.
    /// </summary>
    /// <remarks>
    /// For <see cref="CloudBehaviourExceptionReason.PushFailed"/>, every recipient is tried before this is thrown, so
    /// recipients not in <see cref="FailedRecipients"/> received the push.
    /// </remarks>
    public sealed class CloudBehaviourException : System.Exception
    {
        /// <summary>What went wrong.</summary>
        public CloudBehaviourExceptionReason Reason { get; }

        /// <summary>
        /// The type of the push that failed, for <see cref="CloudBehaviourExceptionReason.PushFailed"/>: the message type as pushed,
        /// including the <c>cloudbehaviour:</c> prefix.
        /// </summary>
        public string MessageType { get; }

        /// <summary>
        /// The recipients that didn't receive the push, each with the reason, for
        /// <see cref="CloudBehaviourExceptionReason.PushFailed"/>. A behaviour that publishes to its scope's channel
        /// (a session behaviour without <c>[SyncView]</c> projections) sends one push for the whole session, so a
        /// failed <see cref="CloudBehaviour.SynchronizeAsync"/> has a single entry, keyed by the session ID rather
        /// than a player ID.
        /// </summary>
        public IReadOnlyDictionary<string, string> FailedRecipients { get; }

        /// <summary>Initializes a <see cref="CloudBehaviourExceptionReason.PushFailed"/> exception for the given recipients.</summary>
        /// <param name="messageType">The type of the push that failed.</param>
        /// <param name="failedRecipients">The recipients that didn't receive the push, each with the reason.</param>
        public CloudBehaviourException(string messageType, IReadOnlyDictionary<string, string> failedRecipients)
            : base(Describe(messageType, failedRecipients))
        {
            Reason = CloudBehaviourExceptionReason.PushFailed;
            MessageType = messageType;
            FailedRecipients = failedRecipients;
        }

        static string Describe(string messageType, IReadOnlyDictionary<string, string> failedRecipients)
        {
            var players = new List<string>();
            foreach (var failure in failedRecipients)
            {
                players.Add($"{failure.Key} ({failure.Value})");
            }
            return $"Failed to push {messageType} to {string.Join(", ", players)}";
        }
    }
#endif

    /// <summary>
    /// Synchronizes a <see cref="CloudBehaviour"/>'s state to all players in scope.
    /// </summary>
    public interface ICloudSynchronizer
    {
        /// <summary>
        /// Sends a push message to all players in the scope to synchronize the values.
        /// </summary>
        /// <returns>The task for the synchronization.</returns>
        public Task SynchronizeAsync();
    }
}
