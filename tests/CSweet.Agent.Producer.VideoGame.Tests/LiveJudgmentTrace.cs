using System.Text.Json;

namespace CSweet.Agent.Producer.VideoGame.Tests;

// Opt-in, synthetic harness inputs only. Each call owns a new record even
// when the agent rejects the answer or the test fails after the callback.
internal static class LiveJudgmentTrace
{
    internal static async Task RecordAsync(string scenario,int call,JsonElement request,string answer)
    {
        var directory=Environment.GetEnvironmentVariable("CSWEET_PRODUCER_TRACE");
        if (string.IsNullOrWhiteSpace(directory)) return;
        var path=Path.Combine(directory,$"{scenario}-{call:D3}.json");
        await using var stream=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        await JsonSerializer.SerializeAsync(stream,new {
            scenario,call,
            messages=request.GetProperty("messages"),
            instructions=request.TryGetProperty("instructions",out var instructions) ? instructions.GetString() : null,
            answer
        });
    }
}
