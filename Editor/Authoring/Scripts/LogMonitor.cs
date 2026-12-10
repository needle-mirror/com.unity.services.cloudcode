#if UNITY_6000_7_OR_NEWER

using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Unity.Services.CloudCode.Authoring.Editor.Core.IO;
using UnityEngine;

namespace Unity.Services.CloudCode.Authoring.Editor.Scripts
{
    /// <summary>
    /// Asynchronously monitors a specified log file for new entries, acting as a file tailer.
    /// This class maintains its read state across domain reloads and editor sessions by persisting
    /// the caught-up byte position in a file beside the log. It is also resilient to external file truncations.
    /// </summary>
    class LogMonitor
    {
        readonly IFileSystem m_FileSystem;
        readonly FileInfo m_LogFile;
        readonly string m_MonitorTag;

        FileStream m_FileStream;
        StreamReader m_StreamReader;
        long m_CaughtUpPosition;
        long m_LastWrittenPosition;
        bool m_WriteFailureLogged;

        /// <summary>
        /// Event triggered whenever a new, complete line is appended to the monitored log file.
        /// </summary>
        internal event Action<string> OnLogMessageReceived;

        /// <summary>
        /// Initializes a new instance of the <see cref="LogMonitor"/> class.
        /// </summary>
        /// <param name="fileSystem">Authoring services injected file system wrapper used for IO operations.</param>
        /// <param name="logFile">File descriptor of the log file to be monitored.</param>
        /// <param name="monitorTag">A unique tag identifying this monitor, used for logging.</param>
        /// <exception cref="Exception">Throws if the target log file does not exist on disk at the time of initialization.</exception>
        internal LogMonitor(IFileSystem fileSystem, FileInfo logFile, string monitorTag)
        {
            m_FileSystem = fileSystem;
            m_LogFile = logFile;
            m_MonitorTag = monitorTag;
        }

        bool DoesLogFileExist()
        {
            return !string.IsNullOrEmpty(m_LogFile?.FullName) && m_FileSystem.FileExists(m_LogFile.FullName);
        }

        /// <summary>
        /// Initiates a continuous, asynchronous polling loop that tails the log file.
        /// </summary>
        /// <param name="pollingInterval">The duration to pause between read attempts when the end of the file is reached.</param>
        /// <param name="cancellationToken">A token used to gracefully terminate the monitoring loop.</param>
        /// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
        internal async Task StartMonitor(TimeSpan pollingInterval, CancellationToken cancellationToken)
        {
            if (m_FileStream != null || m_StreamReader != null)
            {
                Debug.LogWarning($"[{m_MonitorTag}]: Log Monitor has already been started");
                return;
            }

            try
            {
                await WaitForLogFileAndCreateStreams(cancellationToken);
                while (!cancellationToken.IsCancellationRequested)
                {
                    CorrectFileStreamIfLogFileChanged();
                    var line = await m_StreamReader!.ReadLineAsync();
                    if (line is not null)
                    {
                        OnLogMessageReceived?.Invoke(line);
                        continue;
                    }

                    // Only at end of file is the stream position exact; read-ahead elsewhere would skip lines.
                    m_CaughtUpPosition = m_FileStream.Position;
                    SaveCaughtUpPosition();
                    await Task.Delay(pollingInterval, cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
                // No-op
            }
            catch (Exception e)
            {
                Debug.LogError($"[{m_MonitorTag}]: Error while tailing log file. {e}");
            }
            finally
            {
                if (m_StreamReader != null)
                {
                    SaveCaughtUpPosition();
                    m_StreamReader.Dispose();
                }

                if (m_FileStream != null)
                    await m_FileStream.DisposeAsync();
            }
        }

        async Task WaitForLogFileAndCreateStreams(CancellationToken cancellationToken)
        {
            while (!DoesLogFileExist())
            {
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
            }

            m_CaughtUpPosition = LoadPosition();
            m_LastWrittenPosition = m_CaughtUpPosition;
            m_FileStream = new FileStream(m_LogFile.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            m_FileStream.Seek(m_CaughtUpPosition, SeekOrigin.Begin);
            m_StreamReader = new StreamReader(m_FileStream);
        }

        void CorrectFileStreamIfLogFileChanged()
        {
            // Seeking past the end succeeds and a cleared file does not reset the stream, so compare lengths.
            if (m_FileStream.Length >= Math.Max(m_FileStream.Position, m_CaughtUpPosition))
                return;

            m_FileStream.Seek(0L, SeekOrigin.Begin);
            m_StreamReader.DiscardBufferedData();
            m_CaughtUpPosition = 0L;
            SaveCaughtUpPosition();
        }

        string PositionFilePath => m_LogFile.FullName + ".position";

        long LoadPosition()
        {
            try
            {
                var text = File.ReadAllText(PositionFilePath);
                if (long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var position) && position > 0)
                    return position;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                // A missing or unreadable position file means start from the beginning.
            }

            return 0L;
        }

        void SaveCaughtUpPosition()
        {
            if (m_CaughtUpPosition == m_LastWrittenPosition)
                return;

            try
            {
                // Swap in a complete file so a kill mid-write never leaves an empty position behind.
                var tempPath = PositionFilePath + ".tmp";
                File.WriteAllText(tempPath, m_CaughtUpPosition.ToString(CultureInfo.InvariantCulture));
                if (File.Exists(PositionFilePath))
                    File.Replace(tempPath, PositionFilePath, null);
                else
                    File.Move(tempPath, PositionFilePath);
                m_LastWrittenPosition = m_CaughtUpPosition;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                if (m_WriteFailureLogged)
                    return;

                m_WriteFailureLogged = true;
                Debug.LogWarning($"[{m_MonitorTag}]: Could not save log file position. {e.Message}");
            }
        }
    }
}

#endif
