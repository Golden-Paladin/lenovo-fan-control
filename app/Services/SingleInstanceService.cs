using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LegionFanControl.Services
{
    public sealed class SingleInstanceService : IDisposable
    {
        private const string MutexName = @"Local\LegionFanControl_SingleInstance_Mutex";
        private const string PipeName = "LegionFanControl_Activate_Pipe_v1";

        private Mutex _mutex;
        private CancellationTokenSource _cts;

        public bool TryAcquireOrActivateExisting(Action onActivateRequested)
        {
            _mutex = new Mutex(true, MutexName, out bool createdNew);
            if (!createdNew)
            {
                SignalExistingInstance();
                _mutex.Dispose();
                _mutex = null;
                return false;
            }

            _cts = new CancellationTokenSource();
            StartPipeServer(onActivateRequested, _cts.Token);
            return true;
        }

        private static void SignalExistingInstance()
        {
            try
            {
                using (NamedPipeClientStream client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out))
                {
                    client.Connect(1200);
                    byte[] msg = Encoding.UTF8.GetBytes("SHOW");
                    client.Write(msg, 0, msg.Length);
                    client.Flush();
                }
            }
            catch
            {
                // Best effort activation
            }
        }

        private static void StartPipeServer(Action onActivateRequested, CancellationToken token)
        {
            Task.Run(async () =>
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        using (NamedPipeServerStream server = new NamedPipeServerStream(PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
                        {
                            await server.WaitForConnectionAsync(token).ConfigureAwait(false);
                            byte[] buffer = new byte[32];
                            int read = await server.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false);
                            if (read > 0)
                            {
                                string cmd = Encoding.UTF8.GetString(buffer, 0, read).Trim();
                                if (cmd == "SHOW")
                                {
                                    onActivateRequested?.Invoke();
                                }
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch
                    {
                        await Task.Delay(200, token).ConfigureAwait(false);
                    }
                }
            }, token);
        }

        public void Dispose()
        {
            try { _cts?.Cancel(); } catch { }
            try { _cts?.Dispose(); } catch { }
            if (_mutex != null)
            {
                try { _mutex.ReleaseMutex(); } catch { }
                _mutex.Dispose();
                _mutex = null;
            }
        }
    }
}
