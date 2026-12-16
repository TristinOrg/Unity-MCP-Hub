namespace Tristin.MCPManager.Unity;

/// <summary>Unity-side recorder for the Hub-managed Coplay package.</summary>
internal static class ActivityBridge
{
    internal const string RelativePath = "Editor/Helpers/McpLogRecord.cs";
    internal const string Source = """
        using System;
        using System.Runtime.InteropServices;
        using Microsoft.Win32.SafeHandles;
        using System.Text;
        using System.Threading;
        using Newtonsoft.Json;
        using Newtonsoft.Json.Linq;

        namespace MCPForUnity.Editor.Helpers
        {
            /// <summary>Forwards completed tool calls to the local Hub without writing project logs.</summary>
            internal static class McpLogRecord
            {
                private static readonly string PipeName = "Tristin.UnityMCPHub." + System.Diagnostics.Process.GetCurrentProcess().Id;
                private static int pending;
                internal static bool IsEnabled { get; set; } = true;

                internal static void Log(string commandType, JObject parameters, string type, string status, long durationMs, string error = null)
                {
                    if (!IsEnabled || type == "resource")
                        return;

                    try
                    {
                        var record = new JObject
                        {
                            ["ts"] = DateTime.UtcNow.ToString("O"),
                            ["tool"] = commandType,
                            ["action"] = parameters?["action"],
                            ["params"] = parameters,
                            ["status"] = status,
                            ["ms"] = durationMs,
                            ["error"] = error
                        };
                        var payload = Encoding.UTF8.GetBytes(record.ToString(Formatting.None));
                        if (payload.Length > 262144)
                        {
                            record["params"] = new JObject { ["details"] = "Large payload omitted" };
                            payload = Encoding.UTF8.GetBytes(record.ToString(Formatting.None));
                        }
                        if (Interlocked.Increment(ref pending) <= 32)
                            ThreadPool.QueueUserWorkItem(Send, payload);
                        else
                            Interlocked.Decrement(ref pending);
                    }
                    catch (Exception) { /* Diagnostics must not affect the tool response. */ }
                }

                // Unity 2022's Mono pipe client uses Unix sockets even on Windows.
                [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
                private static extern SafeFileHandle CreateFile(string name, uint access, uint share,
                    IntPtr security, uint mode, uint flags, IntPtr template);

                [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
                private static extern bool WaitNamedPipe(string name, uint timeout);

                [DllImport("kernel32.dll")]
                private static extern bool WriteFile(SafeFileHandle pipe, byte[] data, int length,
                    out int written, IntPtr overlapped);

                private static void Send(object state)
                {
                    try
                    {
                        var path = @"\\.\pipe\" + PipeName;
                        var bytes = (byte[])state;
                        for (int attempt = 0; attempt < 4; attempt++)
                        {
                            using var pipe = CreateFile(path, 0x40000000, 0, IntPtr.Zero, 3, 0x00100000, IntPtr.Zero);
                            if (!pipe.IsInvalid)
                            {
                                WriteFile(pipe, bytes, bytes.Length, out _, IntPtr.Zero);
                                return;
                            }
                            if (!WaitNamedPipe(path, 500))
                                return;
                        }
                    }
                    catch (Exception) { /* Hub disconnected or stopped. */ }
                    finally { Interlocked.Decrement(ref pending); }
                }
            }
        }
        """;
}
