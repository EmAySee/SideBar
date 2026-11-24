using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DesktopToolbar.Services
{
    public sealed class PinRequest
    {
        public string Mode { get; set; } = "main"; // "main", "bar", "new", "pick"
        public string BarFileName { get; set; } = "";
        public List<string> Paths { get; set; } = new();
    }

    public static class PinIpcService
    {
        private static string PipeName => $"SideBar.PinPipe.{Environment.UserName}";

        public static bool TryParsePinArgs(string[] args, out PinRequest? request)
        {
            request = null;
            if (args == null || args.Length == 0)
            {
                return false;
            }

            string flag = args[0].Trim().ToLowerInvariant();
            switch (flag)
            {
                case "--pin-main":
                    if (args.Length >= 2)
                    {
                        request = new PinRequest { Mode = "main", Paths = CollectPaths(args, 1) };
                        return request.Paths.Count > 0;
                    }
                    break;

                case "--pin-bar":
                    if (args.Length >= 3)
                    {
                        request = new PinRequest
                        {
                            Mode = "bar",
                            BarFileName = args[1],
                            Paths = CollectPaths(args, 2)
                        };
                        return request.Paths.Count > 0;
                    }
                    break;

                case "--pin-new":
                    if (args.Length >= 2)
                    {
                        request = new PinRequest { Mode = "new", Paths = CollectPaths(args, 1) };
                        return request.Paths.Count > 0;
                    }
                    break;

                case "--pin-pick":
                    if (args.Length >= 2)
                    {
                        request = new PinRequest { Mode = "pick", Paths = CollectPaths(args, 1) };
                        return request.Paths.Count > 0;
                    }
                    break;
            }

            return false;
        }

        private static List<string> CollectPaths(string[] args, int startIndex)
        {
            var list = new List<string>();
            for (int i = startIndex; i < args.Length; i++)
            {
                string candidate = args[i].Trim().Trim('"');
                if (!string.IsNullOrWhiteSpace(candidate))
                {
                    list.Add(candidate);
                }
            }
            return list;
        }

        public static bool TrySendToRunningInstance(PinRequest request, int timeoutMs = 1500)
        {
            try
            {
                using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
                client.Connect(timeoutMs);

                string json = JsonSerializer.Serialize(request);
                byte[] bytes = Encoding.UTF8.GetBytes(json);
                client.Write(bytes, 0, bytes.Length);
                client.Flush();
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static CancellationTokenSource StartServer(Action<PinRequest> onRequestReceived)
        {
            var cts = new CancellationTokenSource();
            _ = ListenLoopAsync(onRequestReceived, cts.Token);
            return cts;
        }

        private static async Task ListenLoopAsync(Action<PinRequest> onRequestReceived, CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await using var server = new NamedPipeServerStream(
                        PipeName,
                        PipeDirection.In,
                        NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);

                    await server.WaitForConnectionAsync(token);

                    using var reader = new StreamReader(server, Encoding.UTF8);
                    string payload = await reader.ReadToEndAsync(token);
                    if (!string.IsNullOrWhiteSpace(payload))
                    {
                        PinRequest? request = JsonSerializer.Deserialize<PinRequest>(payload);
                        if (request != null && request.Paths.Count > 0)
                        {
                            onRequestReceived(request);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    await Task.Delay(250, token).ConfigureAwait(false);
                }
            }
        }
    }
}

