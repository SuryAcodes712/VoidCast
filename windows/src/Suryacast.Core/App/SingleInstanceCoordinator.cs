using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Suryacast.Core.App
{
    /// <summary>
    /// Ensures only one interactive instance of Suryacast 4K runs per user session
    /// and forwards secondary launch clicks to activate the existing window.
    /// </summary>
    public sealed class SingleInstanceCoordinator : IDisposable
    {
        private const string ActivationCommand = "ACTIVATE";

        private readonly string _instanceKey;
        private readonly Mutex _mutex;
        private bool _ownsMutex;
        private CancellationTokenSource? _listenerCts;
        private Task? _listenerTask;
        private bool _disposed;

        public bool IsPrimaryInstance => _ownsMutex;
        public string PipeName { get; }

        public SingleInstanceCoordinator(string instanceKey = "Suryacast4K_SingleInstance")
        {
            if (string.IsNullOrWhiteSpace(instanceKey))
                throw new ArgumentException("Instance key cannot be empty.", nameof(instanceKey));

            _instanceKey = instanceKey;
            int sessionId = Process.GetCurrentProcess().SessionId;
            PipeName = $"{_instanceKey}_S{sessionId}_Pipe";
            _mutex = new Mutex(initiallyOwned: true, $@"Local\{_instanceKey}_Mutex", out bool createdNew);

            if (createdNew)
            {
                _ownsMutex = true;
            }
            else
            {
                try
                {
                    _ownsMutex = _mutex.WaitOne(0, false);
                }
                catch (AbandonedMutexException)
                {
                    // Previous primary crashed without releasing the mutex; reclaim primary ownership.
                    _ownsMutex = true;
                }
            }
        }

        /// <summary>
        /// Starts listening for activation signals from secondary logo launches.
        /// </summary>
        public void StartActivationListener(Action onActivate)
        {
            if (!_ownsMutex || _disposed || _listenerTask != null)
                return;

            _listenerCts = new CancellationTokenSource();
            CancellationToken ct = _listenerCts.Token;

            _listenerTask = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        using var server = new NamedPipeServerStream(
                            PipeName,
                            PipeDirection.In,
                            1,
                            PipeTransmissionMode.Byte,
                            PipeOptions.Asynchronous);

                        await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                        using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 128, leaveOpen: true);
                        string? line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                        if (string.Equals(line, ActivationCommand, StringComparison.Ordinal))
                        {
                            onActivate?.Invoke();
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch
                    {
                        if (ct.IsCancellationRequested)
                            break;
                        try
                        {
                            await Task.Delay(200, ct).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                    }
                }
            }, ct);
        }

        /// <summary>
        /// Signals an already-running primary instance to focus its main window.
        /// </summary>
        public bool SignalExistingInstance(int timeoutMs = 1500)
        {
            if (_disposed)
                return false;

            try
            {
                using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
                client.Connect(timeoutMs);
                using var writer = new StreamWriter(client, Encoding.UTF8, bufferSize: 128, leaveOpen: true);
                writer.WriteLine(ActivationCommand);
                writer.Flush();
                return true;
            }
            catch
            {
                return false;
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;

            try
            {
                _listenerCts?.Cancel();
            }
            catch { }

            try
            {
                _listenerCts?.Dispose();
            }
            catch { }

            if (_ownsMutex)
            {
                try
                {
                    _mutex.ReleaseMutex();
                }
                catch { }
                _ownsMutex = false;
            }

            _mutex.Dispose();
        }
    }
}
