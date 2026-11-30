using System.Net;
using System.Text.Json.Nodes;
using Back2Earth.Backend;
using Microsoft.Extensions.Logging.Abstractions;

namespace Back2Earth.Backend.Tests;

/// <summary>A model that answers with whatever the test says, and remembers what it was asked.</summary>
internal sealed class FakeGenerator(Func<string, IReadOnlyList<Turn>, string>? answer = null) : ITextGenerator
{
    public Func<string, IReadOnlyList<Turn>, string> Answer { get; set; } = answer ?? ((_, _) => "Okay.");
    public List<(string System, IReadOnlyList<Turn> Turns)> Calls { get; } = [];

    public Task<string> GenerateAsync(string system, IReadOnlyList<Turn> turns, int maxTokens, TimeSpan timeout,
        CancellationToken ct = default)
    {
        lock (Calls) Calls.Add((system, turns.ToList()));
        return Task.FromResult(Answer(system, turns));
    }
}

/// <summary>A model that must never be called.</summary>
internal sealed class ForbiddenGenerator : ITextGenerator
{
    public Task<string> GenerateAsync(string system, IReadOnlyList<Turn> turns, int maxTokens, TimeSpan timeout,
        CancellationToken ct = default) => throw new Xunit.Sdk.XunitException("provider called");
}

internal sealed class FakeVoice : IVoiceSynthesizer
{
    public List<string> Spoken { get; } = [];

    public Task<byte[]> SynthesizeAsync(string text, string voiceId, CancellationToken ct = default)
    {
        lock (Spoken) Spoken.Add(text);
        return Task.FromResult("ID3"u8.ToArray().Concat(new byte[300]).ToArray());
    }
}

/// <summary>Answers HTTP requests from a function, recording each request body.</summary>
internal sealed class StubHandler(Func<HttpRequestMessage, string, HttpResponseMessage> respond) : HttpMessageHandler
{
    public List<(HttpRequestMessage Request, string Body)> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        Requests.Add((request, body));
        return respond(request, body);
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
}

internal static class Fixtures
{
    public static JsonObject Load(string name) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", name)))!.AsObject();

    public static JsonObject Obj(string json) => JsonNode.Parse(json)!.AsObject();

    public static Companion NewCompanion(BackendOptions options, ITextGenerator generator, IVoiceSynthesizer? voice = null) =>
        new(options, generator, new AudioStore(10, voice ?? new FakeVoice(), options.ElevenLabsModel), NullLogger<Companion>.Instance);
}
