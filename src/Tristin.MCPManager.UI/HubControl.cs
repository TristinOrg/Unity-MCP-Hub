using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Tristin.MCPManager.UI.ViewModels;

namespace Tristin.MCPManager.UI;

internal sealed record HubRequest(string Command, string? Target);
internal sealed record HubResult(bool Ok, object? Data = null, string? Error = null);

internal static class HubControl
{
    private const string PipeName = "Tristin.UnityMCPHub.Control.v1";
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // Started on the Avalonia dispatcher so that every request uses the same UI-bound sessions.
    public static async Task ListenAsync(MainViewModel model, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 16,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try { await pipe.WaitForConnectionAsync(token); }
                catch
                {
                    pipe.Dispose();
                    throw;
                }
                _ = ServeAsync(pipe, model, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private static async Task ServeAsync(NamedPipeServerStream pipe, MainViewModel model, CancellationToken token)
    {
        using (pipe)
        try
        {
            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            HubResult result;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                var line = await reader.ReadLineAsync(timeout.Token);
                if (line == null)
                    return;
                var request = JsonSerializer.Deserialize<HubRequest>(line, Json) ?? throw new JsonException();
                result = new HubResult(true, await model.ControlAsync(request.Command, request.Target));
            }
            catch (Exception ex) { result = new HubResult(false, Error: ex.Message); }
            await writer.WriteLineAsync(JsonSerializer.Serialize(result, Json));
        }
        catch (IOException) { /* The requesting process has exited. */ }
    }

    public static async Task<HubResult> SendAsync(HubRequest request)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try { await pipe.ConnectAsync(350); }
            catch (TimeoutException)
            {
                using var process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--background")
                {
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                });
                await pipe.ConnectAsync(10000);
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(8));
            using var reader = new StreamReader(pipe);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
            await writer.WriteLineAsync(JsonSerializer.Serialize(request, Json));
            var line = await reader.ReadLineAsync(timeout.Token);
            return JsonSerializer.Deserialize<HubResult>(line ?? throw new IOException("Hub closed."), Json)!;
        }
        catch (TimeoutException)
        {
            return new HubResult(false, Error: "Hub control unavailable. Exit older Hub versions and retry.");
        }
        catch (Exception ex) { return new HubResult(false, Error: ex.Message); }
    }
}
