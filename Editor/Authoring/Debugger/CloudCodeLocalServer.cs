#if UNITY_6000_3_OR_NEWER
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;
using System.Threading;
using System.Threading.Tasks;
using Unity.Services.CloudCode.Authoring.Editor.Core.Dotnet;
using Unity.Services.CloudCode.Authoring.Editor.Core.Model;
using Unity.Services.CloudCode.Authoring.Editor.Analytics;
using Unity.Services.CloudCode.Authoring.Editor.Debugger.Apis;
using Unity.Services.CloudCode.Authoring.Editor.Debugger.Deployment;
using Unity.Services.CloudCode.Authoring.Editor.Deployment.Modules;
using Unity.Services.CloudCode.Authoring.Editor.Logging;
using Unity.Services.CloudCode.Authoring.Editor.Modules;
using Unity.Services.CloudCode.Authoring.Editor.Projects;
using Unity.Services.CloudCode.Authoring.Editor.Projects.Dotnet;
using Unity.Services.CloudCode.Authoring.Editor.Projects.Settings;
using Unity.Services.CloudCode.Editor.Shared.Infrastructure.IO;
using Unity.Services.Core.Editor;
using Unity.Services.Core.Editor.Environments;
using Unity.Services.DeploymentApi.Editor;
using UnityEditor;
using UnityEngine;
using MainThreadScheduler = Unity.Services.CloudCode.Authoring.Client.Scheduler;
using ILogger = Unity.Services.CloudCode.Authoring.Editor.Core.Logging.ILogger;
using LocalCloudCodeServerStatus = Unity.Services.CloudCode.Authoring.Editor.Debugger.ICloudCodeLocalServer.LocalCloudCodeServerStatus;
using ILastSuccessfulDeploymentStore = Unity.Services.CloudCode.Authoring.Editor.Deployment.ILastSuccessfulDeploymentStore;
using DeploymentTarget = Unity.Services.CloudCode.Authoring.Editor.Core.Model.LastSuccessfulDeploymentInfo.DeploymentTarget;
using ClearStateResult = Unity.Services.CloudCode.Authoring.Editor.Debugger.ICloudCodeLocalServer.ClearStateResult;

using Unity.Services.CloudCode.Authoring.Editor.Core.Analytics;
using Unity.Services.CloudCode.Authoring.Editor.Core.Debugger.Exceptions;

namespace Unity.Services.CloudCode.Authoring.Editor.Debugger
{
    class CloudCodeLocalServer : ICloudCodeLocalServer
    {
        const int k_InvalidPID = -1;
        const string k_ServerUrl = "http://localhost";
        const int k_HealthCheckIntervalMs = 1000;

        // Core's GatewayTokens hands out a cached token until 30 minutes before it
        // expires (k_RefreshGracePeriod), so pushing every 10 minutes keeps at least 20 minutes of headroom.
        // Revisit this if that grace period ever drops near 10 minutes.
        const int k_AdminTokenRefreshIntervalMs = 10 * 60 * 1000;
        const int k_MaxRetainedServerLogs = 5;

        // How often the startup wait re-checks whether the server process died while the health
        // check is still retrying.
        const int k_StartupExitPollMs = 250;

        // A cold start on a loaded machine can take longer to bind its port than one health check's retries cover.
        static readonly TimeSpan k_StartupTimeout = TimeSpan.FromSeconds(30);

        // A launch failure's stderr is a full stack trace; the first frames identify it, the rest
        // only belong in the log file.
        const int k_MaxStartupErrorLines = 8;

        // Upper bound on waiting for stderr to reach EOF after the process exits. Delivery is
        // asynchronous, so the fatal line can still be in flight when the exit is observed; without
        // this wait the failure is occasionally reported as having produced no output at all.
        const int k_StartupErrorFlushMs = 2000;

        static readonly Regex k_BindFailurePattern = new Regex(
            @"Failed to bind to address https?://(?:\[[^\]]*\]|[^\s/:\[\]]+):([0-9]+)", RegexOptions.CultureInvariant);

        const string K_ServerPidKey = "LOCAL_CLOUD_CODE_PID";
        internal const string K_ServerStatus = "LOCAL_CLOUD_CODE_STATUS";
        const string K_ServerFailure = "LOCAL_CLOUD_CODE_FAILURE";
        const string k_ServerNoLogFile = "LOCAL_CLOUD_CODE_NO_LOG_FILE";
        const string K_ServerStartTicksKey = "LOCAL_CLOUD_CODE_START_TICKS";
        const string k_ServerModulesRootKey = "LOCAL_CLOUD_CODE_MODULES_ROOT";
        // Must match where the debugger writes it: LocalScopeHost puts scope state in <modules>/ScopeState.
        const string k_CloudCodeLocalStatePath = "ScopeState";

        // The level the server process is launched with. Verbose logging is a scripting define, so
        // this is fixed at compile time: enabling it recompiles, and the server picks the new level
        // up the next time it starts.
        const LocalServerLogLevel k_ServerLogLevel =
            VerboseLogging.k_Enabled ? LocalServerLogLevel.Verbose : LocalServerLogLevel.Information;

        // Required dependencies
        internal IEnvironmentsApi m_EnvironmentsApi;
        readonly ILogger m_Logger;
        readonly IProcessRunner m_ProcessRunner;
        readonly CloudCodeModuleReferenceLocalDeployCommand m_CloudCodeLocalDeployCommand;
    #if UNITY_6000_7_OR_NEWER
        readonly CloudCodeModuleDeployCommand m_CloudCodeModuleDeployCommand;
    #endif
        readonly EditorCloudCodeLocalModuleDeploymentHandler m_DeployHandler;
        readonly ILocalServerAnalytics m_Analytics;
        readonly LocalServerRunClock m_RunClock = new LocalServerRunClock();
        internal IAccessTokens AccessTokens { get; set; }
        internal ILastSuccessfulDeploymentStore DeploymentStore { get; set; }

        // Launches with --local-only-mode. See LocalServerMode for what the mode lifts on this side.
        internal bool LocalOnlyMode
        {
            get => LocalServerMode.LocalOnly;
            set => LocalServerMode.LocalOnly = value;
        }

        const string k_LocalOnlyGatewayToken = "local-only";
        readonly ICloudCodePreferences m_Preferences;
        readonly IDotnetRunner m_DotnetRunner;
        readonly ICloudCodeLocalServerApi m_LocalServerClient;
        readonly CloudCodeModuleReferenceCollection m_CloudCodeModuleReferenceCollection;
#if UNITY_6000_7_OR_NEWER
        readonly CloudCodeModuleCollection m_CloudCodeModuleCollection;
#endif

        // Handling of Server status and states
        LocalCloudCodeServerStatus m_CurrentServerStatus;
        CancellationTokenSource m_CancellationTokenSource;
        // Set before a reload, after which the next domain's restore owns the server and its persisted state.
        internal bool Unloading { get; set; }
        // The start and stop in flight, so a later call can wait for one to settle before it reports.
        Task m_StartTask = Task.CompletedTask;
        Task m_StopTask = Task.CompletedTask;

        internal ICloudCodeLocalServerApi LocalServerClient => m_LocalServerClient;

        internal Task StartTask => m_StartTask;

        /// <summary>Ends the health checks and token refreshes this instance runs, as a domain reload does.</summary>
        /// <returns>The token a restore after the reload runs on, which Stop cancels.</returns>
        internal CancellationToken CancelBackgroundTasks()
        {
            m_CancellationTokenSource.Cancel();
            m_CancellationTokenSource = new CancellationTokenSource();
            return m_CancellationTokenSource.Token;
        }
        int m_CurrentServerPid;
        long m_CurrentServerStartTicks;
        string m_LastKnownFailure;
        // Not persisted: every failure is reported in the same call stack that records it.
        string m_LastFailureErrorCode;
        string m_LastFailureErrorData;
        LocalServerLogTailer m_LogTailer;

        // stderr arrives on a background thread while the launching thread waits on the health check.
        readonly ConcurrentQueue<string> m_StartupErrors = new ConcurrentQueue<string>();

        // The command line the server process was last launched with, for tests to assert against.
        internal string LastServerLaunchArguments { get; private set; }
        public event EventHandler<LocalCloudCodeServerStatus> OnServerStatusChanged;

        CloudCodeLocalServerSettings m_CloudCodeLocalServerSettings = null;

        internal CloudCodeLocalServerSettings CloudCodeLocalServerSettings
        {
            get
            {
                if (m_CloudCodeLocalServerSettings == null)
                {
                    m_CloudCodeLocalServerSettings = CloudCodeLocalServerSettings.GetOrCreate();
                }
                return m_CloudCodeLocalServerSettings;
            }
        }

#if UNITY_6000_7_OR_NEWER
        internal CloudCodeLocalServer(
            ILogger logger,
            IProcessRunner processRunner,
            CloudCodeModuleReferenceLocalDeployCommand cloudCodeLocalDeployCommand,
            CloudCodeModuleDeployCommand cloudCodeModuleDeployCommand,
            EditorCloudCodeLocalModuleDeploymentHandler deployHandler,
            IEnvironmentsApi environmentsApi,
            IAccessTokens accessTokens,
            ICloudCodePreferences preferences,
            IDotnetRunner dotnetRunner,
            CloudCodeModuleReferenceCollection cloudCodeModuleReferenceCollection,
            CloudCodeModuleCollection cloudCodeModuleCollection,
            ILocalServerAnalytics analytics,
            ILastSuccessfulDeploymentStore deploymentStore)
        {
            AccessTokens = accessTokens;
            DeploymentStore = deploymentStore;
            m_Logger = logger;
            m_ProcessRunner = processRunner;
            m_CloudCodeLocalDeployCommand = cloudCodeLocalDeployCommand;
            m_CloudCodeModuleDeployCommand = cloudCodeModuleDeployCommand;
            m_DeployHandler = deployHandler;
            m_EnvironmentsApi = environmentsApi;
            m_CancellationTokenSource = new CancellationTokenSource();
            m_Preferences = preferences;
            m_DotnetRunner = dotnetRunner;
            m_CloudCodeModuleReferenceCollection = cloudCodeModuleReferenceCollection;
            m_CloudCodeModuleCollection = cloudCodeModuleCollection;
            m_Analytics = analytics;

            // Local debug server client setup with the current port configuration
            var endpoint = $"{k_ServerUrl}:{GetPort()}";
            m_LocalServerClient = new CloudCodeLocalServerApi(endpoint, logger);

            Initialize();
        }

#else
        internal CloudCodeLocalServer(
            ILogger logger,
            IProcessRunner processRunner,
            CloudCodeModuleReferenceLocalDeployCommand cloudCodeLocalDeployCommand,
            EditorCloudCodeLocalModuleDeploymentHandler deployHandler,
            IEnvironmentsApi environmentsApi,
            IAccessTokens accessTokens,
            ICloudCodePreferences preferences,
            IDotnetRunner dotnetRunner,
            CloudCodeModuleReferenceCollection cloudCodeModuleReferenceCollection,
            ILocalServerAnalytics analytics,
            ILastSuccessfulDeploymentStore deploymentStore)
        {
            AccessTokens = accessTokens;
            DeploymentStore = deploymentStore;
            m_Logger = logger;
            m_ProcessRunner = processRunner;
            m_CloudCodeLocalDeployCommand = cloudCodeLocalDeployCommand;
            m_DeployHandler = deployHandler;
            m_EnvironmentsApi = environmentsApi;
            m_CancellationTokenSource = new CancellationTokenSource();
            m_Preferences = preferences;
            m_DotnetRunner = dotnetRunner;
            m_CloudCodeModuleReferenceCollection = cloudCodeModuleReferenceCollection;
            m_Analytics = analytics;

            // Local debug server client setup with the current port configuration
            var endpoint = $"{k_ServerUrl}:{GetPort()}";
            m_LocalServerClient = new CloudCodeLocalServerApi(endpoint, logger);

            Initialize();
        }

#endif

        void Initialize()
        {
            m_LogTailer = new LocalServerLogTailer(m_Logger);
            // SessionState, not EditorPrefs: this state belongs to this Editor process and must only
            // survive domain reloads, since the server exits with its parent Editor (--parent-pid).
            m_CurrentServerPid = SessionState.GetInt(K_ServerPidKey, k_InvalidPID);
            long.TryParse(SessionState.GetString(K_ServerStartTicksKey, null), out m_CurrentServerStartTicks);
            m_CancellationTokenSource = new CancellationTokenSource();

            m_LastKnownFailure = SessionState.GetString(K_ServerFailure, null);
            m_LastKnownFailure = string.IsNullOrEmpty(m_LastKnownFailure) ? null : m_LastKnownFailure;

            if (!Enum.TryParse(SessionState.GetString(K_ServerStatus, null), true, out m_CurrentServerStatus))
                m_CurrentServerStatus = LocalCloudCodeServerStatus.Idle;

            OnApplicationRestore();

            // Ensure all servers are stopped when the application quits
            EditorApplication.quitting += OnApplicationQuit;

            EditorApplication.playModeStateChanged += OnPlayModeStateChanged;

            AssemblyReloadEvents.beforeAssemblyReload += OnBeforeAssemblyReload;
        }

        // From Unity 7000 a reload keeps running tasks alive, and they would pin the unloaded scripts in memory.
        internal void OnBeforeAssemblyReload()
        {
            // A stop has cancelled a start that hasn't unwound yet, so finish the stop before the reload stops its handlers.
            if (!m_StartTask.IsCompleted && m_CancellationTokenSource.IsCancellationRequested)
                ForceStopLocalServerSafe();

            Unloading = true;
            CancelBackgroundTasks();
        }

        void OnPlayModeStateChanged(PlayModeStateChange state)
        {
            if (state != PlayModeStateChange.ExitingEditMode
                || m_CurrentServerStatus != LocalCloudCodeServerStatus.Started
                || LocalOnlyMode
                || !LocalAutoDeployer.IsMainEditor())
                return;

            _ = PushAdminToken(m_CancellationTokenSource.Token);
        }

        void OnApplicationRestore()
        {
#if MPPM_API_AVAILABLE_V2_0_OR_NEWER && UNITY_6000_3_OR_NEWER
            // TODO - Remove and Implement proper disabling of Local Server once UUM-131667 is fixed.
            // Ideally we should only register the Local server within Authoring Services in the Main Editor.
            // However, an inhibiting MPPM bug prevents CurrentPlayer API access within InitializeOnLoad
            // triggered by Authoring Services for startup singletons and Toolbar Bootstraps. As such,
            // this code temporary mitigates the issue by doing this check after InitializeOnLoad and
            // performing restoration if needed.
            EditorApplication.delayCall += () =>
            {
                if (LocalAutoDeployer.IsMainEditor())
                    RestoreLocalServer(m_CancellationTokenSource.Token);
            };
#else
            RestoreLocalServer(m_CancellationTokenSource.Token);
#endif
        }

        void OnApplicationQuit()
        {
            // Clones read the main Editor's server from the shared EditorPrefs; closing one must not stop it.
            if (!LocalAutoDeployer.IsMainEditor())
                return;

            // Sanity check
            if (m_CurrentServerStatus == LocalCloudCodeServerStatus.Idle &&
                m_CurrentServerPid == k_InvalidPID)
                return;

            // The server can be in any state at Unity shutdown.
            // Stop any ongoing tasks, attempt stop, else force stop the server to reset state.
            // Note: Avoid hanging the quit process with long running tasks.
            try
            {
                // Attempt a graceful shutdown within time limit
                Task.Run(RequestShutdownAndCheck).Wait(TimeSpan.FromSeconds(2d));
            }
            catch (Exception)
            {
                // No-op.
            }
            finally
            {
                // Always safely stop all operations.
                // This becomes a no-op if the server is already gracefully terminated.
                ForceStopLocalServerSafe();
            }
        }

        public ushort GetPort()
        {
            return CloudCodeLocalServerSettings.Port;
        }

        public void SetPort(ushort port)
        {
            CloudCodeLocalServerSettings.Port = port;
        }

        public TextAsset GetSecretsFile()
        {
            return CloudCodeLocalServerSettings.SecretsFile;
        }

        public void SetSecretsFile(TextAsset path)
        {
            CloudCodeLocalServerSettings.SecretsFile = path;
        }

        async Task ResumeStartingServer(CancellationToken cancellationToken)
        {
            try
            {
                if (!await AwaitHealthy(m_LocalServerClient, () => !IsLocalServerProcess(m_CurrentServerPid), k_StartupTimeout,
                        cancellationToken))
                {
                    const string kExitedMessage = "The local Cloud Code server exited while it was starting.";
                    SetAndTrackServerFailure(kExitedMessage);
                    SetDeployStatusWithState("Local Server Error", kExitedMessage, SeverityLevel.Error);
                    m_Logger.LogError(kExitedMessage);
                    ForceStopLocalServerSafe();
                    return;
                }

                ResumeStartedServer(cancellationToken);
                m_Logger.LogInfo($"Connected to local server on port {GetPort()}");
            }
            catch (OperationCanceledException)
            {
                ForceStopLocalServerSafe();
            }
            catch (Exception e)
            {
                SetAndTrackServerFailure(e.Message, AnalyticsErrorCode.FromException(e), AnalyticsErrorData.FromException(e));
                SetDeployStatusWithState("Local Server Error", e.Message, SeverityLevel.Error);
                m_Logger.LogError($"Local Server Restore Failed: {e}");
                ForceStopLocalServerSafe();
            }
        }

        void ResumeStartedServer(CancellationToken cancellationToken)
        {
            // Resume Health check.
            SetAndTrackServerStatus(LocalCloudCodeServerStatus.Started);
            _ = Task.Run(
                () => PeriodicHealthCheckTask(m_LocalServerClient,
                    () => IsLocalServerProcess(m_CurrentServerPid), OnHealthCheckPingsFail, cancellationToken),
                cancellationToken);

            StartAdminTokenRefresh(pushImmediately: true, cancellationToken);

            m_Logger.LogVerbose("Local Server has Restored to a Started State.");
        }

        public int GetServerPid()
        {
            return m_CurrentServerPid;
        }

        // Test seam: redirects the log folder, e.g. to one the server cannot write to.
        internal static string s_ServerLogDirectoryOverride;

        internal static string ServerLogDirectory => s_ServerLogDirectoryOverride ??
            LocalServerLogReader.ServerLogDirectory(CloudCodeInitializer.k_LocalServerProjectRoot);

        bool RunsWithoutLogFile
        {
            get => SessionState.GetBool(k_ServerNoLogFile, false);
            set => SessionState.SetBool(k_ServerNoLogFile, value);
        }

        public string GetLogDirectory() => ServerLogDirectory;

        public string GetModulesDirectory() => EditorCloudCodeLocalModuleDeploymentHandler.GetModuleDestinationDir();

        public string GetLogFilePath()
        {
            return LocalServerLogReader.ResolveLogFile(
                m_LogTailer.LogFilePath, ServerLogDirectory,
                RunsWithoutLogFile && m_CurrentServerStatus != LocalCloudCodeServerStatus.Idle);
        }

        public ClearStateResult ClearServerState()
        {
            var modulesPath = EditorCloudCodeLocalModuleDeploymentHandler.GetModuleDestinationDir();
            var serverStatePath = PathUtils.Join(modulesPath, k_CloudCodeLocalStatePath);
            var result = ClearStateResult.Cleared;

            try
            {
                if (Directory.Exists(serverStatePath))
                {
                    Directory.Delete(serverStatePath, true);
                }
                else
                {
                    result = ClearStateResult.NothingToClear;
                    m_Logger.LogInfo($"No local Cloud Code server state to clear at {serverStatePath}.");
                }
            }
            catch (Exception e)
            {
                result = ClearStateResult.Failed;
                m_Logger.LogError($"Error when clearing local server state: {e.Message}");
            }

            m_Analytics.SendServerStateClearedEvent();
            return result;
        }

        public LocalCloudCodeServerStatus GetCurrentServerStatus()
        {
            return m_CurrentServerStatus;
        }

        public string GetLastServerFailure()
        {
            return m_LastKnownFailure;
        }

        public Task StartCompilationAndService(bool restore) => StartCompilationAndService(restore, localOnlyMode: false);

        // Every fresh start sets the mode, and only the test harness asks for local-only, so a mode that a
        // stopped test run left on never reaches a start made from the Editor. A restore resumes the server
        // the mode was set for.
        internal Task StartCompilationAndService(bool restore, bool localOnlyMode)
        {
            // Sanity check
            if (!restore && m_CurrentServerStatus != LocalCloudCodeServerStatus.Idle)
                return m_StartTask;

            if (!restore)
                LocalOnlyMode = localOnlyMode;

            m_StartTask = RunStartCompilationAndService();
            return m_StartTask;
        }

        async Task RunStartCompilationAndService()
        {
            SetAndTrackServerStatus(LocalCloudCodeServerStatus.Preparing);
            SetAndTrackServerFailure(null);
            RunsWithoutLogFile = false;

            try
            {
                m_CancellationTokenSource = new CancellationTokenSource();
                var cancelToken = m_CancellationTokenSource.Token;

                if (!LocalOnlyMode)
                {
                    var environment = await m_EnvironmentsApi.ValidateEnvironmentAsync();
                    cancelToken.ThrowIfCancellationRequested();
                    if (environment.Failed)
                        throw new Exception($"Cannot start the local Cloud Code server. {environment.ErrorMessage}");
                }

                m_Logger.LogVerbose($"Connecting to new local server on port {GetPort()}");

                // IsDotnetAvailable repairs an invalid or empty configured path by falling back
                // to resolving "dotnet" from PATH and persisting the working value, so the
                // compile step and the server launch below both get a valid executable.
                var configuredDotnetPath = m_Preferences.DotnetPath;
                if (!await m_DotnetRunner.IsDotnetAvailable())
                {
                    var tried = string.IsNullOrWhiteSpace(configuredDotnetPath)
                        ? DotnetExecutable.DescribeFallback()
                        : $"the configured path '{configuredDotnetPath}' and {DotnetExecutable.DescribeFallback()}";
                    throw new Exception($"Could not find a usable .NET SDK. Tried {tried}. " +
                        "Set a valid .NET SDK path at Preferences > Cloud Code > .NET Path. A .NET or ASP.NET Core runtime on its own is not enough.");
                }

                // Fail fast on the problems that would otherwise only show up as the server process
                // dying moments after launch, with nothing but a refused connection to go on.
                await EnsureRequiredPortsAvailable(cancelToken);
                await EnsureServerRuntimeAvailable(cancelToken);

                cancelToken.ThrowIfCancellationRequested();

                m_DeployHandler.UpdateDeployStatuses(GetAllModules(), "Queued", severity: SeverityLevel.Info, shouldLog: false);

                // Create a token should the user want to cancel mid-launch.
                // Generate the Deploy all modules (native and referenced) in preparation for Local CC Deploy
                var deployedLocation = await CompileAndDeployAllModules(cancelToken);

                cancelToken.ThrowIfCancellationRequested();

                // Now start the server pointed to the compiled module directories
                await StartLocalServer(deployedLocation, cancelToken);
            }
            catch (Exception e)
            {
                if (e is not OperationCanceledException)
                {
                    SetAndTrackServerFailure(
                        e.Message, AnalyticsErrorCode.FromException(e), AnalyticsErrorData.FromException(e));
                    m_Logger.LogError($"Local Server Start Failed. Error message: {e.Message}");
                }

                // If Generation or server start fails, enforce fallback.
                SetAndTrackServerStatus(LocalCloudCodeServerStatus.Idle);
            }
        }

        public async Task StopCompilationAndService()
        {
            // Sanity check
            if (m_CurrentServerStatus == LocalCloudCodeServerStatus.Stopping)
            {
                await m_StopTask;
                return;
            }

            // Clear CCMR status (no longer deployed)
            ClearDeploymentStatus();

            try
            {
                // Cancel any pending tasks
                if (!m_CancellationTokenSource.IsCancellationRequested)
                    m_CancellationTokenSource.Cancel();

                // A start still preparing or launching only reaches Idle once it observes the cancellation.
                await m_StartTask;

                // After the await: a start can still fail for its own reasons while it unwinds.
                SetAndTrackServerFailure(null);

                // Stop the service if it had started
                if (m_CurrentServerStatus == LocalCloudCodeServerStatus.Started)
                {
                    m_StopTask = StopLocalServer();
                    await m_StopTask;
                }
            }
            catch (Exception e)
            {
                if (e is not OperationCanceledException)
                {
                    SetAndTrackServerFailure(
                        e.Message, AnalyticsErrorCode.FromException(e), AnalyticsErrorData.FromException(e));
                    m_Logger.LogError($"Local Server Stop Failed. Error message: {e.Message}");
                }

                // If Stopping fails, enforce fallback.
                SetAndTrackServerStatus(LocalCloudCodeServerStatus.Idle);
            }
        }

        #region ModuleGeneration

        // Generates and compiles modules in preparation for Local CC Server deployment
        async Task<string> CompileAndDeployAllModules(CancellationToken cancellationToken)
        {
            if (!LocalOnlyMode)
                await m_EnvironmentsApi.RefreshAsync();
            cancellationToken.ThrowIfCancellationRequested();

            var referencedModules = m_CloudCodeModuleReferenceCollection.ToList();
            var referencedModulesDir =
                await m_CloudCodeLocalDeployCommand.CompileAndDeployAsync(referencedModules, DeploymentOrigin.Automatic, cancellationToken);

            // Abort early if a cancellation request was done.
            cancellationToken.ThrowIfCancellationRequested();

#if UNITY_6000_7_OR_NEWER
            var cloudCodeModules = m_CloudCodeModuleCollection.ToList();
            var cloudCodeModulesDir = await m_CloudCodeModuleDeployCommand.GenerateAndDeployToLocalAsync(cloudCodeModules, DeploymentOrigin.Automatic, cancellationToken);

            // If we have native and reference modules, ensure they are deployed to the same location.
            if (!string.IsNullOrEmpty(referencedModulesDir) &&
                !string.IsNullOrEmpty(cloudCodeModulesDir) &&
                referencedModulesDir != cloudCodeModulesDir)
            {
                throw new Exception("Deployment Failure: Mismatched deployed locations for Cloud Code and Referenced modules.");
            }

            // Now start the server pointed to the compiled module directories
            return referencedModulesDir ?? cloudCodeModulesDir;
#else
            return referencedModulesDir;
#endif
        }

        List<IModuleItem> GetAllModules()
        {
            var referencedModules = m_CloudCodeModuleReferenceCollection.ToList();
            List<IModuleItem> allModuleItems = new List<IModuleItem>();
#if UNITY_6000_7_OR_NEWER
            var cloudCodeModules = m_CloudCodeModuleCollection.ToList();
            allModuleItems.AddRange(cloudCodeModules);
#endif
            allModuleItems.AddRange(referencedModules);
            return allModuleItems;
        }

        #endregion

        #region Local Server

        async Task StartLocalServer(string compiledModuleDir, CancellationToken cancellationToken)
        {
            SetAndTrackServerStatus(LocalCloudCodeServerStatus.Starting);

            // Start the Local Cloud Code Server process, point it to modules
            try
            {
                var compiledCloudCodeServerPath = GetLocalCloudCodeServerPath();
                var secretsFile = GetSecretsFile();
                var secretsPath = "";
                if (secretsFile != null)
                {
                    // Have to call GetDirectoryName() because GetAssetPath() returns a value relative to the parent directory of Application.dataPath
                    secretsPath = Path.GetFullPath(FileUtil.GetPhysicalPath(AssetDatabase.GetAssetPath(secretsFile)), Path.GetDirectoryName(Application.dataPath));
                }
                ;
                var port = GetPort();
                var logDir = ServerLogDirectory;
                var logReady = TryPrepareServerLogFile(logDir, DateTime.Now, k_MaxRetainedServerLogs, out var logfile, out var logFailure);

                if (logReady)
                {
                    // Tail the server's log file into the Editor console, so log capture survives domain reloads.
                    m_LogTailer.Start(logfile);
                }
                else
                {
                    m_Logger.LogWarning(
                        $"The local Cloud Code server will run without a log file because {logDir} is not writable: {logFailure}");
                    m_LogTailer.Stop();
                    RunsWithoutLogFile = true;
                }

                var editorProcess = Process.GetCurrentProcess();
                var startInfo = new ProcessStartInfo()
                {
                    WindowStyle = ProcessWindowStyle.Hidden,
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    FileName = DotnetExecutable.Resolve(m_Preferences.DotnetPath),
                    Arguments = $"\"{compiledCloudCodeServerPath}\" run" +
                        $" -p \"{compiledModuleDir}\"" +
                        (logReady ? $" --log-file \"{logfile}\"" : "") +
                        $" --log-level {k_ServerLogLevel}" +
                        $" --port {port}" +
                        $" --parent-pid {editorProcess.Id}" +
                        $" --parent-start-ticks {editorProcess.StartTime.ToUniversalTime().Ticks}" +
                        (string.IsNullOrEmpty(secretsPath) ? "" : $" -s \"{secretsPath}\"") +
                        (LocalOnlyMode ? " --local-only-mode" : "")
                };

                // Recorded so tests can assert on what the server was actually launched with. The log
                // line below is Verbose (it is long, and one per start), so it is not an observation
                // point anything can rely on.
                LastServerLaunchArguments = $"{startInfo.FileName} {startInfo.Arguments}";
                m_Logger.LogVerbose($"Starting local server with arguments {LastServerLaunchArguments}");

                // The server refuses to start without a token. In local-only mode it only mints service
                // tokens with it, and swallows their failure, so a signed-out start gets a placeholder.
                var gatewayToken = await AccessTokens.GetServicesGatewayTokenAsync();
                if (string.IsNullOrEmpty(gatewayToken) && LocalOnlyMode)
                    gatewayToken = k_LocalOnlyGatewayToken;
                startInfo.EnvironmentVariables["GATEWAY_JWT"] = gatewayToken;

                // Re-check now that compilation is done; the ports may have been taken meanwhile.
                await EnsureRequiredPortsAvailable(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();

                // Reset the Client's configuration to point to the new port
                ((CloudCodeLocalServerApi)m_LocalServerClient).Configuration.BasePath = $"{k_ServerUrl}:{port}";
                EditorPrefs.SetInt(CloudCodeInitializer.k_LocalServerPortPrefsKey, port);
                AssetDatabase.SaveAssetIfDirty(CloudCodeLocalServerSettings);

                // Ongoing logs are surfaced by tailing the server's log file (which survives domain
                // reloads). stderr is captured only for the launch phase to surface early/fatal
                // crashes the server can't yet write to that file (missing runtime, bad dotnet path,
                // exceptions before its logger is configured). Disposing the handle when this method
                // returns ends the capture; the running process is re-acquired later by PID.
                while (m_StartupErrors.TryDequeue(out _)) {}
                var standardErrorEnd = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var process = m_ProcessRunner.RunAsyncFireAndForget(
                    startInfo, OnServerStartupError, () => standardErrorEnd.TrySetResult(true));
                SetAndTrackServerPid(process.Id);
                var startTicks = ReadStartTicks(process);
                SetAndTrackServerStartTicks(startTicks);
                SetAndTrackServerModulesRoot(process.Id, startTicks, compiledModuleDir);

                // If the user force cancels, abort
                cancellationToken.ThrowIfCancellationRequested();

                // Perform health checks until the Server is fully running, it dies, or we time out.
                await AwaitServerReady(process, port, standardErrorEnd.Task, cancellationToken);

                cancellationToken.ThrowIfCancellationRequested();

                // The server came up, so anything on stderr was not fatal - but it is still the only
                // place that output exists, so surface it rather than dropping it on the floor.
                while (m_StartupErrors.TryDequeue(out var startupError))
                {
                    if (!string.IsNullOrWhiteSpace(startupError))
                        m_Logger.LogWarning($"[Local Server] {startupError}");
                }

                // The server started. This is the one line about it a user needs, so it is the
                // counterpart to the verbose "Connecting to ..." above: the server's own port
                // announcement is plumbing, and the state transition is traced by
                // SetAndTrackServerStatus.
                SetAndTrackServerStatus(LocalCloudCodeServerStatus.Started);
                _ = Task.Run(() => PeriodicHealthCheckTask(m_LocalServerClient,
                        () => IsLocalServerProcess(m_CurrentServerPid), OnHealthCheckPingsFail, cancellationToken),
                    cancellationToken);
                StartAdminTokenRefresh(pushImmediately: false, cancellationToken);
                m_Logger.LogInfo($"Connected to local server on port {GetPort()}");
            }
            catch (Exception e)
            {
                if (e is not OperationCanceledException)
                {
                    SetAndTrackServerFailure(
                        e.Message, AnalyticsErrorCode.FromException(e), AnalyticsErrorData.FromException(e));
                    SetDeployStatusWithState("Local Server Error", e.Message, SeverityLevel.Error);
                }

                // In an event of failure, ensure that any resources are stopped
                ForceStopLocalServerSafe();
                throw;
            }
        }

        async Task StopLocalServer()
        {
            SetAndTrackServerStatus(LocalCloudCodeServerStatus.Stopping);

            try
            {
                // Cancel any running tasks if not yet already
                if (!m_CancellationTokenSource.IsCancellationRequested)
                    m_CancellationTokenSource.Cancel();

                // Process Sanity check using the PID
                if (!IsLocalServerProcess(m_CurrentServerPid))
                {
                    m_Logger.LogWarning("The local Cloud Code server had already stopped.");
                    ForceStopLocalServerSafe();
                    return;
                }

                using var process = Process.GetProcessById(m_CurrentServerPid);

                // Perform graceful termination, wait for the server to gracefully stop
                // If the server had not yet stopped, force kill it.
                await RequestShutdownAndCheck();
                if (!process.HasExited)
                    throw new Exception("Server has failed to stop.");

                var exitCode = TryGetExitCode(process);
                if (exitCode == null)
                    m_Logger.LogVerbose("Could not read the local Cloud Code server's exit code.");
                else if (exitCode != 0)
                    m_Logger.LogError($"Server has exited with an error ExitCode: {exitCode}");

                m_LogTailer.Stop();

                SetAndTrackServerPid(k_InvalidPID);
                SetAndTrackServerStatus(LocalCloudCodeServerStatus.Idle);
                m_Logger.LogVerbose("Local Server has Stopped.");
            }
            catch (Exception e)
            {
                m_Logger.LogError($"Failed to stop the local Cloud Code server: {e.Message}");
                SetAndTrackServerFailure(
                    e.Message, AnalyticsErrorCode.FromException(e), AnalyticsErrorData.FromException(e));

                // In an event of failure, ensure that any resources are stopped
                ForceStopLocalServerSafe();
            }
        }

        async Task RequestShutdownAndCheck()
        {
            // Sanity check, return if no process tracked.
            if (m_CurrentServerPid == k_InvalidPID)
                return;

            // Sanity check, return if already exited.
            using var process = Process.GetProcessById(m_CurrentServerPid);
            if (process.HasExited)
                return;

            // Signal shutdown and check.
            var gracefulTimeoutSeconds = await m_LocalServerClient.Shutdown(CancellationToken.None);
            for (int i = 0; i < gracefulTimeoutSeconds.shutdowntimeoutSeconds; i++)
            {
                if (process.HasExited)
                    return;

                await Task.Delay(TimeSpan.FromSeconds(1));
            }
        }

        void ForceStopLocalServerSafe()
        {
            if (Unloading)
                return;

            try
            {
                if (!m_CancellationTokenSource.IsCancellationRequested)
                    m_CancellationTokenSource.Cancel();

                // Kill the tracked PID if we have it
                if (m_CurrentServerPid != k_InvalidPID && IsLocalServerProcess(m_CurrentServerPid))
                    m_ProcessRunner.Stop(m_CurrentServerPid);
            }
            catch (Exception)
            {
                // Force stopping here. No-op.
            }
            finally
            {
                m_LogTailer.Stop();
                SetAndTrackServerPid(k_InvalidPID);
                SetAndTrackServerStatus(LocalCloudCodeServerStatus.Idle);
            }

            m_Logger.LogVerbose("Local Server has Force Stopped.");
        }

        bool IsLocalServerProcess(int pid)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                return !process.HasExited && IsLocalServerProcess(process, m_Preferences.DotnetPath, m_CurrentServerStartTicks);
            }
            catch (Exception)
            {
                return false;
            }
        }

        // A reused PID can land on any process, other dotnet hosts included, so the start time recorded at
        // launch must match too. An unreadable name or start time counts as not ours.
        internal static bool IsLocalServerProcess(Process process, string dotnetPath, long recordedStartTicks)
        {
            try
            {
                // Mono on Linux can report the whole argv[0] path rather than just the executable's name.
                var name = Path.GetFileName(process.ProcessName);
                if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    name = name.Substring(0, name.Length - ".exe".Length);
                var configuredName = string.IsNullOrWhiteSpace(dotnetPath)
                    ? null
                    : Path.GetFileNameWithoutExtension(dotnetPath);

                if (!string.Equals(name, "dotnet", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(name, configuredName, StringComparison.OrdinalIgnoreCase))
                    return false;

                // Only a server launched before start times were recorded has none; the name is all there is.
                if (recordedStartTicks == 0)
                    return true;

                return Math.Abs(ReadStartTicks(process) - recordedStartTicks) < TimeSpan.TicksPerSecond;
            }
            catch (Exception)
            {
                return false;
            }
        }

        static long ReadStartTicks(Process process)
        {
            try
            {
                return process.StartTime.ToUniversalTime().Ticks;
            }
            catch (Exception)
            {
                return 0;
            }
        }

        internal void RestoreLocalServer(CancellationToken cancellationToken)
        {
            Unloading = false;

            // Under MPPM this runs deferred, so a start or stop can land after the reload and before it; that
            // operation already owns the server, and the state it set is not a previous session's to restore.
            if (!m_StartTask.IsCompleted || !m_StopTask.IsCompleted)
                return;

            // Sanity check, No pid was set, no server was started.
            if (m_CurrentServerPid == k_InvalidPID &&
                m_CurrentServerStatus == LocalCloudCodeServerStatus.Idle &&
                m_LastKnownFailure == null)
            {
                // Clears what a crashed session of this project may have published for Play Mode.
                EditorPrefs.DeleteKey(CloudCodeInitializer.k_LocalServerPidPrefsKey);
                return;
            }

            // Do not restore failures
            if (m_LastKnownFailure != null)
            {
                // A start that never launched persists its failure with no pid or status behind it, and
                // that failure outlives this call, so warning on it would repeat on every later reload.
                if (m_CurrentServerPid != k_InvalidPID ||
                    m_CurrentServerStatus != LocalCloudCodeServerStatus.Idle)
                {
                    WarnLocalServerNotRestored($"its last run failed - {m_LastKnownFailure}");
                }

                // In failure situations, always ensure Local CC server is restartable
                ForceStopLocalServerSafe();
                return;
            }

            // If restoring from a compilation stage, start from the beginning.
            if (m_CurrentServerPid == k_InvalidPID && m_CurrentServerStatus == LocalCloudCodeServerStatus.Preparing)
            {
                _ = StartCompilationAndService(true);
                return;
            }

            try
            {
                using var process = Process.GetProcessById(m_CurrentServerPid);
                if (process.HasExited)
                    throw new Exception("Local Server has Exited.");

                // After an Editor crash the server exits with it, and the OS can hand its PID to another program.
                if (!IsLocalServerProcess(process, m_Preferences.DotnetPath, m_CurrentServerStartTicks))
                {
                    WarnLocalServerNotRestored($"its process id {m_CurrentServerPid} now belongs to another program");
                    ForceStopLocalServerSafe();
                    return;
                }

                // At this point we have a PID, look at the current status.
                // If we were restoring to a stopping state, stop the server.
                if (m_CurrentServerStatus == LocalCloudCodeServerStatus.Stopping)
                {
                    m_Logger.LogVerbose("Local Server has Restored to a Stopping State.");
                    m_StopTask = StopLocalServer();
                    return;
                }

                // A null root means the server was started by a version that deployed elsewhere.
                if (!IsSameFolder(
                        ReadRecordedModulesRoot(
                            SessionState.GetString(k_ServerModulesRootKey, null), m_CurrentServerPid, m_CurrentServerStartTicks),
                        EditorCloudCodeLocalModuleDeploymentHandler.GetModuleDestinationDir()))
                {
                    WarnLocalServerNotRestored("it loads modules from a folder this version no longer deploys to");
                    ForceStopLocalServerSafe();
                    return;
                }

                // Resume tailing the server log file from the persisted offset.
                m_LogTailer.Restore();

                // A reload during the startup wait leaves a live server that may not be listening yet.
                if (m_CurrentServerStatus == LocalCloudCodeServerStatus.Starting)
                {
                    m_StartTask = ResumeStartingServer(cancellationToken);
                    return;
                }

                ResumeStartedServer(cancellationToken);
            }
            catch (Exception e)
            {
                if (e is not OperationCanceledException && e is not ArgumentException)
                {
                    SetAndTrackServerFailure(
                        e.Message, AnalyticsErrorCode.FromException(e), AnalyticsErrorData.FromException(e));
                    SetDeployStatusWithState("Local Server Error", e.Message, SeverityLevel.Error);
                    m_Logger.LogError($"Local Server Restore Failed: {e}");
                }
                else if (e is not OperationCanceledException)
                {
                    WarnLocalServerNotRestored($"its process is gone - {e.Message}");
                }

                // In an event of failure, ensure that any resources are stopped
                ForceStopLocalServerSafe();
            }
        }

        // Without this the reversion is invisible: the server is gone, the SDK silently routes play mode
        // to the cloud, and the only trace is a pid of -1 in the local server status.
        void WarnLocalServerNotRestored(string reason)
        {
            m_Logger.LogWarning(
                $"The local Cloud Code server was not restored because {reason}. Cloud Code calls from play"
                + " mode now go to the deployed service. Start the local server again to return to local mode.");
        }

        string GetLocalCloudCodeServerPath()
        {
            var packageInfo = UnityEditor.PackageManager.PackageInfo.FindForAssembly(GetType().Assembly);
            return PathUtils.Join(packageInfo.resolvedPath, "Editor", "CloudCodeDebugger~", "CloudCodeDebugger.dll");
        }

        // The server creates its own log file, so a project folder we can't write to must not block startup:
        // false means launch without --log-file.
        internal static bool TryPrepareServerLogFile(string logDir, DateTime now, int maxRetained, out string logFile, out string failure)
        {
            try
            {
                Directory.CreateDirectory(logDir);
                var probe = Path.Combine(logDir, $".write-test-{Guid.NewGuid():N}");
                File.WriteAllBytes(probe, Array.Empty<byte>());
                File.Delete(probe);
            }
            catch (Exception e)
            {
                logFile = null;
                failure = e.Message;
                return false;
            }

            // The server creates this run's log file after this returns, so pruning leaves one slot free for it.
            PruneServerLogs(logDir, maxRetained - 1);
            logFile = PathUtils.Join(logDir, LocalServerLogReader.ServerLogFileName(now));
            failure = null;
            return true;
        }

        // Keeps the most recent per-run server logs and deletes the rest, so they don't accumulate
        // without bound. Best-effort: any file that can't be enumerated or deleted is skipped.
        internal static void PruneServerLogs(string logDir, int maxRetained)
        {
            try
            {
                if (!Directory.Exists(logDir))
                    return;

                var logs = Directory.GetFiles(logDir, LocalServerLogReader.k_ServerLogSearchPattern);
                if (logs.Length <= maxRetained)
                    return;

                Array.Sort(logs, (a, b) => File.GetLastWriteTimeUtc(b).CompareTo(File.GetLastWriteTimeUtc(a)));
                for (var i = maxRetained; i < logs.Length; i++)
                {
                    try
                    {
                        File.Delete(logs[i]);
                    }
                    catch (Exception)
                    {
                        // A locked/removed file is fine to skip; it'll be pruned on a later run.
                    }
                }
            }
            catch (Exception)
            {
                // Pruning is non-critical cleanup; never let it disrupt server startup.
            }
        }

        void OnHealthCheckPingsFail()
        {
            // Sanity check. If a late health check ping returns with a failure in the middle
            // of the process of stopping, filter that out.
            if (m_CurrentServerStatus == LocalCloudCodeServerStatus.Stopping)
                return;

            const string kHealthCheckFailedMessage = "Local server health check failed";
            SetAndTrackServerFailure(kHealthCheckFailedMessage);

            // Post successful server launch, we need to clear deployment status before updating with warning
            SetDeployStatusWithState("Local Server Offline ", kHealthCheckFailedMessage, SeverityLevel.Error);

            // Finally Force stop any pending processes
            ForceStopLocalServerSafe();
            m_Logger.LogError(kHealthCheckFailedMessage);
        }

        // Buffers the server process's stderr during launch. The server logs everything else to its
        // log file (tailed separately), so stderr only carries early/fatal output that never reaches
        // that file. It is held rather than logged line by line so that, when the process dies during
        // startup, the failure can be reported as one message that names the actual cause instead of
        // the refused connection that follows it.
        void OnServerStartupError(string line)
        {
            m_StartupErrors.Enqueue(line);
        }

        // Waits for the server to answer a health check, but gives up the moment the process dies —
        // otherwise a server that crashed on launch is reported as a refused connection, which says
        // nothing about why it crashed.
        async Task AwaitServerReady(Process process, int port, Task standardErrorEnd, CancellationToken cancellationToken)
        {
            if (await AwaitHealthy(m_LocalServerClient, () => process.HasExited, k_StartupTimeout, cancellationToken))
                return;

            // stderr is delivered asynchronously, so the fatal line the process wrote on its
            // way out can still be in flight when the exit is observed. Wait for the reader
            // to reach EOF - bounded, so a pipe that never closes cannot wedge the start -
            // before concluding anything about what it did or didn't write.
            await Task.WhenAny(standardErrorEnd, Task.Delay(k_StartupErrorFlushMs));
            throw StartupExitFailure(process, port);
        }

        /// <summary>Retries the health check until it answers or <paramref name="timeout"/> passes; false if the process exits first.</summary>
        internal static async Task<bool> AwaitHealthy(ICloudCodeLocalServerApi client, Func<bool> hasExited, TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            var deadline = DateTime.UtcNow + timeout;
            using var attempts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var healthCheck = StartHealthCheck();
            Exception lastFault = null;

            while (true)
            {
                var finished = await Task.WhenAny(healthCheck, Task.Delay(k_StartupExitPollMs, cancellationToken));

                // WhenAny completes rather than throws when the poll delay is cancelled, so the
                // cancellation has to be acted on here or the loop spins.
                cancellationToken.ThrowIfCancellationRequested();

                if (hasExited())
                    return false;

                if (finished == healthCheck)
                {
                    if (healthCheck.IsFaulted && DateTime.UtcNow < deadline)
                    {
                        lastFault = healthCheck.Exception?.GetBaseException();
                        healthCheck = StartHealthCheck();
                        continue;
                    }

                    // Surfaces a genuine health-check failure against a server that is still alive.
                    await healthCheck;
                    return true;
                }

                if (DateTime.UtcNow >= deadline)
                {
                    attempts.Cancel();
                    var message = $"The local Cloud Code server did not answer a health check within {timeout.TotalSeconds:0} seconds.";
                    throw lastFault == null
                        ? new TimeoutException(message)
                        : new TimeoutException($"{message} The last health check failed: {lastFault.Message}", lastFault);
                }
            }

            Task StartHealthCheck()
            {
                var check = client.HealthCheck(attempts.Token);

                // If we abandon the health check below, its failure must still be observed.
                _ = check.ContinueWith(
                    t => _ = t.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted,
                    TaskScheduler.Default);
                return check;
            }
        }

        // Describes a server that exited during startup, leading with whatever it wrote to stderr —
        // that first line is the real cause (a missing runtime, a port conflict, a bad argument).
        string BuildStartupExitMessage(Process process)
        {
            var errorLines = new List<string>();
            while (m_StartupErrors.TryDequeue(out var line))
            {
                if (!string.IsNullOrWhiteSpace(line))
                    errorLines.Add(line.Trim());
            }

            var exitCode = TryGetExitCode(process);
            var summary = exitCode.HasValue
                ? $"The local Cloud Code server exited during startup (exit code {exitCode.Value})."
                : "The local Cloud Code server exited during startup.";

            if (errorLines.Count == 0)
            {
                return $"{summary} It wrote no error output; see the server log for details.";
            }

            var detail = string.Join("\n", errorLines.Take(k_MaxStartupErrorLines));
            if (errorLines.Count > k_MaxStartupErrorLines)
                detail += $"\n... ({errorLines.Count - k_MaxStartupErrorLines} more lines)";

            return $"{summary}\n{detail}";
        }

        Exception StartupExitFailure(Process process, int port)
        {
            var message = BuildStartupExitMessage(process);
            if (IndicatesBindFailure(message, port))
            {
                m_Logger.LogVerbose(message);
                return new PortInUseException(LocalServerPort.InUseMessage(port));
            }

            return IndicatesPortConflict(message) ? new PortInUseException(message) : new Exception(message);
        }

        // The server only ever hands us text, so this is the one place a port conflict has to be
        // recognised by reading it. The ports it binds for clustering are not configurable, so the
        // user's chosen port can be free and the server still dies on one they were never told about.
        internal static bool IndicatesPortConflict(string message)
        {
            return message.IndexOf("already in use", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        internal static bool IndicatesBindFailure(string message, int port)
        {
            foreach (Match match in k_BindFailurePattern.Matches(message))
            {
                if (int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var boundPort)
                    && boundPort == port)
                    return true;
            }

            return false;
        }

        static int? TryGetExitCode(Process process)
        {
            try
            {
                return process.ExitCode;
            }
            catch (Exception)
            {
                // The handle can be gone by the time we ask; the stderr detail still stands on its own.
                return null;
            }
        }

        internal void SetAndTrackServerPid(int value)
        {
            if (Unloading)
                return;
            SessionState.SetInt(K_ServerPidKey, value);
            EditorPrefs.SetInt(CloudCodeInitializer.k_LocalServerPidPrefsKey, value);
            m_CurrentServerPid = value;
            m_Logger.LogVerbose($"Local Server tracked with PID: {value}");

            if (value == k_InvalidPID)
                SetAndTrackServerStartTicks(0);
        }

        internal void SetAndTrackServerStartTicks(long value)
        {
            if (Unloading)
                return;
            SessionState.SetString(K_ServerStartTicksKey, value.ToString(CultureInfo.InvariantCulture));
            m_CurrentServerStartTicks = value;
        }

        internal static bool IsSameFolder(string recorded, string current)
        {
            if (string.IsNullOrEmpty(recorded))
                return false;

            // Windows and macOS file systems are case-insensitive by default; Linux is not.
            var comparison = Application.platform == RuntimePlatform.LinuxEditor
                ? StringComparison.Ordinal
                : StringComparison.OrdinalIgnoreCase;
            return string.Equals(
                Path.GetFullPath(recorded).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(current).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                comparison);
        }

        internal void SetAndTrackServerModulesRoot(int pid, long startTicks, string value)
        {
            if (Unloading)
                return;
            if (value == null)
                SessionState.EraseString(k_ServerModulesRootKey);
            else
                SessionState.SetString(
                    k_ServerModulesRootKey,
                    string.Join("|", pid.ToString(CultureInfo.InvariantCulture),
                        startTicks.ToString(CultureInfo.InvariantCulture), value));
        }

        // The root is only trusted for the process it was recorded with; a server started by another version
        // replaces the PID and start ticks but leaves this key behind.
        internal static string ReadRecordedModulesRoot(string stored, int pid, long startTicks)
        {
            var parts = stored?.Split(new[] { '|' }, 3);
            if (parts is not { Length: 3 } ||
                parts[0] != pid.ToString(CultureInfo.InvariantCulture) ||
                parts[1] != startTicks.ToString(CultureInfo.InvariantCulture))
                return null;

            return parts[2];
        }

        internal void SetAndTrackServerStatus(LocalCloudCodeServerStatus value)
        {
            if (Unloading)
                return;
            var previous = m_CurrentServerStatus;

            SessionState.SetString(K_ServerStatus, value.ToString());
            m_CurrentServerStatus = value;
            m_Logger.LogVerbose($"Local Server tracked with State: {value}");

            SendLifecycleAnalytics(previous, value);

            // The modules stay on disk, but a stopped server serves none of them; a start deploys them all again.
            if (value == LocalCloudCodeServerStatus.Idle && previous != LocalCloudCodeServerStatus.Idle)
                DeploymentStore.Forget(DeploymentTarget.Local);

            OnServerStatusChanged?.Invoke(this, value);
        }

        void SendLifecycleAnalytics(LocalCloudCodeServerStatus previous, LocalCloudCodeServerStatus next)
        {
            try
            {
                switch (LocalServerLifecycle.Decide(previous, next))
                {
                    case LocalServerEvent.Started:
                        m_RunClock.MarkStarted();
                        m_Analytics.SendServerStartedEvent();
                        break;
                    case LocalServerEvent.StartFailed:
                        // Nothing on record means the start was cancelled, which is neither a
                        // start nor a failure.
                        if (m_LastFailureErrorCode != null)
                            m_Analytics.SendServerStartedEvent(m_LastFailureErrorCode, m_LastFailureErrorData);
                        break;
                    case LocalServerEvent.Stopped:
                        m_Analytics.SendServerStoppedEvent(m_RunClock.ConsumeUpTimeMs());
                        break;
                }
            }
            catch (Exception e)
            {
                m_Logger.LogVerbose($"Failed to send local server analytics: {e.Message}");
            }
        }

        internal void SetAndTrackServerFailure(string value, string errorCode = null, string errorData = null)
        {
            if (Unloading)
                return;
            SessionState.SetString(K_ServerFailure, value ?? string.Empty);
            m_LastKnownFailure = value;
            m_LastFailureErrorCode = errorCode;
            m_LastFailureErrorData = errorData;

            if (value != null)
                m_Logger.LogVerbose($"Local Server tracked with Failure: {value}");
        }

        internal static async Task PeriodicHealthCheckTask(ICloudCodeLocalServerApi client, Func<bool> isServerProcessAlive,
            Action onFail, CancellationToken cancellationToken)
        {
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    try
                    {
                        await client.HealthCheck(cancellationToken);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && isServerProcessAlive())
                    {
                        // A request timeout from a live process means it is busy, e.g. paused at a debugger
                        // breakpoint: keep watching rather than kill it. A wedged server is left to Stop, which
                        // force-kills it. Any other failure still ends monitoring.
                    }

                    await Task.Delay(k_HealthCheckIntervalMs, cancellationToken);
                }
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception)
            {
                // The server failed a health check, or timed out after its process exited.
            }

            // Force terminate whatever is left so the user can start again.
            await Task.Factory.StartNew(() =>
            {
                // A stop or restore that cancelled this monitor meanwhile owns the server now.
                if (!cancellationToken.IsCancellationRequested)
                    onFail();
            }, CancellationToken.None, TaskCreationOptions.None, MainThreadScheduler.ThreadHelper.TaskScheduler);
        }

        void StartAdminTokenRefresh(bool pushImmediately, CancellationToken cancellationToken)
        {
            if (LocalOnlyMode)
                return;

            var scheduler = MainThreadScheduler.ThreadHelper.TaskScheduler;
            if (scheduler == null)
            {
                EditorApplication.delayCall += () =>
                {
                    if (!cancellationToken.IsCancellationRequested && MainThreadScheduler.ThreadHelper.TaskScheduler != null)
                        StartAdminTokenRefresh(pushImmediately, cancellationToken);
                };
                return;
            }

            _ = Task.Factory.StartNew(
                () => PeriodicAdminTokenRefreshTask(pushImmediately, cancellationToken),
                cancellationToken, TaskCreationOptions.None, scheduler)
                .Unwrap();
        }

        async Task PeriodicAdminTokenRefreshTask(bool pushImmediately, CancellationToken cancellationToken)
        {
            try
            {
                if (!pushImmediately)
                    await Task.Delay(k_AdminTokenRefreshIntervalMs, cancellationToken);

                while (!cancellationToken.IsCancellationRequested)
                {
                    await PushAdminToken(cancellationToken);
                    await Task.Delay(k_AdminTokenRefreshIntervalMs, cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
                // The server is stopping.
            }
        }

        async Task PushAdminToken(CancellationToken cancellationToken)
        {
            try
            {
                var token = await AccessTokens.GetServicesGatewayTokenAsync();
                cancellationToken.ThrowIfCancellationRequested();

                // No gateway token (signed out). Keep the server's current token rather than push an empty one.
                if (string.IsNullOrEmpty(token))
                {
                    m_Logger.LogVerbose("Skipped refreshing the local server's gateway token: no signed-in user.");
                    return;
                }

                await m_LocalServerClient.UpdateAdminToken(token, cancellationToken);
                m_Logger.LogVerbose("Refreshed the local server's gateway token.");
            }
            // An HttpClient timeout is also an OperationCanceledException, and that must not stop the loop.
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                // Not fatal: the server keeps its current token, and the next push retries.
                m_Logger.LogWarning($"Could not refresh the local Cloud Code server's gateway token: {e.Message}");
            }
        }

        // Checks every port the server needs, not just the configured one. The Orleans ports are
        // fixed inside the server, so a conflict there is invisible to the user: their chosen port
        // is free, the process starts, and then dies binding a port they were never told about.
        async Task EnsureRequiredPortsAvailable(CancellationToken cancellationToken)
        {
            var port = GetPort();
            if (await LocalServerPort.IsLoopbackListeningAsync(port, cancellationToken))
                throw new PortInUseException(LocalServerPort.InUseMessage(port));
        }

        // The server ships as a framework-dependent build, so the .NET runtimes named in its
        // runtimeconfig.json must be installed. Without this check a missing runtime shows up only
        // as the process exiting immediately, and the required version moves whenever the server is
        // rebuilt against a different target framework - so it is read from the server itself rather
        // than hardcoded here.
        async Task EnsureServerRuntimeAvailable(CancellationToken cancellationToken)
        {
            List<(string name, Version version)> required;
            RollForwardPolicy policy;
            try
            {
                (required, policy) = ReadRequiredFrameworks(GetLocalCloudCodeServerPath());
            }
            catch (Exception e)
            {
                // A check we cannot perform must not block a server that would have started fine.
                m_Logger.LogVerbose($"Could not determine the local server's required .NET runtimes: {e.Message}");
                return;
            }

            foreach (var(name, version) in required)
            {
                List<SemVersion> installed;
                try
                {
                    installed = await m_DotnetRunner.GetAvailableRuntimes(name, cancellationToken);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    m_Logger.LogVerbose($"Could not list installed {name} runtimes: {e.Message}");
                    return;
                }

                if (installed.Any(v => SatisfiesFrameworkRequirement(v?.Version, version, policy)))
                    continue;

                var found = installed.Count == 0
                    ? "none are installed"
                    : $"found {string.Join(", ", installed.Where(v => v != null).Select(v => v.Version.ToString()))}";
                // The SDK carries both frameworks the server declares, so it is the right remedy
                // whichever one is missing.
                throw new Exception(
                    $"The local Cloud Code server requires the {name} {version.Major}.{version.Minor} runtime, but {found}. " +
                    $"Install the .NET SDK {version.Major}.{version.Minor} from " +
                    "https://dotnet.microsoft.com/download/dotnet and restart the Editor.");
            }
        }

        static (List<(string name, Version version)> frameworks, RollForwardPolicy policy) ReadRequiredFrameworks(
            string serverDllPath)
        {
            var configPath = Path.ChangeExtension(serverDllPath, ".runtimeconfig.json");
            var config = JObject.Parse(File.ReadAllText(configPath));
            var options = config["runtimeOptions"];
            var policy = ParseRollForward(options ? ["rollForward"]?.Value<string>());

            // A single-framework app declares "framework"; a web app lists several under "frameworks".
            var declared = new List<JToken>();
            if (options ? ["frameworks"] is JArray many)
                declared.AddRange(many);
            if (options ? ["framework"] is JObject single)
                declared.Add(single);

            var required = new List<(string, Version)>();
            foreach (var framework in declared)
            {
                var name = framework.Value<string>("name");
                if (string.IsNullOrEmpty(name) || !Version.TryParse(framework.Value<string>("version"), out var version))
                    continue;
                required.Add((name, version));
            }

            return (required, policy);
        }

        // The roll-forward policies a runtimeconfig.json may declare, spelled as the host spells them.
        internal enum RollForwardPolicy
        {
            Disable,
            LatestPatch,
            Minor,
            LatestMinor,
            Major,
            LatestMajor,
        }

        // An unset or unrecognised value means the host's default.
        internal static RollForwardPolicy ParseRollForward(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return RollForwardPolicy.Minor;

            switch (value.Trim().ToLowerInvariant())
            {
                case "disable" :
                    return RollForwardPolicy.Disable;
                case "latestpatch" :
                    return RollForwardPolicy.LatestPatch;
                case "latestminor" :
                    return RollForwardPolicy.LatestMinor;
                case "major":
                    return RollForwardPolicy.Major;
                case "latestmajor":
                    return RollForwardPolicy.LatestMajor;
                default:
                    return RollForwardPolicy.Minor;
            }
        }

        // Mirrors the host's roll-forward rules for the policy the app declares.
        internal static bool SatisfiesFrameworkRequirement(
            Version installed, Version required, RollForwardPolicy policy = RollForwardPolicy.Minor)
        {
            if (installed == null || required == null)
                return false;

            if (policy == RollForwardPolicy.Disable)
                return installed == required;

            if (installed.Major != required.Major)
            {
                var majorMayRoll = policy == RollForwardPolicy.Major || policy == RollForwardPolicy.LatestMajor;
                return majorMayRoll && installed.Major > required.Major;
            }

            if (policy == RollForwardPolicy.LatestPatch && installed.Minor != required.Minor)
                return false;

            if (installed.Minor != required.Minor)
                return installed.Minor > required.Minor;

            return installed.Build >= required.Build;
        }

        #endregion

        #region Deployment Status Helper

        void SetDeployStatusWithState(string message, string messageDetail, SeverityLevel messageSeverity)
        {
            var ccms = GetAllModules();
            m_DeployHandler.SetDeployStatusesWithState(ccms, message, messageDetail, messageSeverity);
        }

        void ClearDeploymentStatus()
        {
            var ccms = GetAllModules();
            m_DeployHandler.ClearDeploymentStatuses(ccms);
        }

        #endregion
    }
}
#endif
