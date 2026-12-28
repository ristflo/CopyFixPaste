using System.Net;
using CopyFixPaste.Configuration;
using CopyFixPaste.Core;
using CopyFixPaste.Services.Llm;

namespace CopyFixPaste.Tests;

/// <summary>Changes an environment variable of the whole process, so these tests never run next to others.</summary>
[CollectionDefinition(nameof(EnvironmentVariables), DisableParallelization = true)]
public class EnvironmentVariables;

[Collection(nameof(EnvironmentVariables))]
public class AnthropicEndpointTests
{
    [Fact]
    public async Task Claude_ignores_a_base_url_inherited_from_the_environment()
    {
        const string Variable = "ANTHROPIC_BASE_URL";
        var before = Environment.GetEnvironmentVariable(Variable);
        // Nothing leaves the stub.
        var stub = new StubHandler(_ => StubHandler.Json(HttpStatusCode.Unauthorized,
            """{"type":"error","error":{"type":"authentication_error","message":"no"}}"""));
        try
        {
            Environment.SetEnvironmentVariable(Variable, "https://example.invalid/");
            var provider = new AnthropicProvider(new HttpClient(stub), maxRetries: 0);

            await provider.ProcessAsync("system", "user", "claude-opus-5-5", ThinkingLevel.Default, "synthetic-key", CancellationToken.None);
            await provider.CheckAsync("claude-opus-5-5", "synthetic-key", CancellationToken.None);
        }
        finally
        {
            Environment.SetEnvironmentVariable(Variable, before);
        }

        Assert.Equal(2, stub.Requests.Count);
        Assert.All(stub.Requests, r => Assert.Equal("https://api.anthropic.com", r.Uri.GetLeftPart(UriPartial.Authority)));
        Assert.Equal("/v1/messages", stub.Requests[0].Uri.AbsolutePath);
    }
}
