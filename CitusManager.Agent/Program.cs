using System.Text.Json;
using System.Text.Json.Serialization;

namespace CitusManager.Agent;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length != 1 || !Path.IsPathFullyQualified(args[0]))
        {
            Console.Error.WriteLine("Usage: CitusManager.Agent <absolute-local-config.json>");
            return 2;
        }
        try
        {
            var json = await File.ReadAllBytesAsync(args[0]);
            var options = JsonSerializer.Deserialize<BackupAgentClientOptions>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                PropertyNameCaseInsensitive = false,
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
            }) ?? throw new AgentJobValidationException("Agent configuration is invalid.");
            using var shutdown = new CancellationTokenSource();
            Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; shutdown.Cancel(); };
            await new BackupAgentClient(options).RunAsync(shutdown.Token);
            return 0;
        }
        catch (OperationCanceledException) { return 0; }
        catch (Exception)
        {
            Console.Error.WriteLine("Agent stopped because configuration, authorization, or local state is invalid.");
            return 1;
        }
    }
}
