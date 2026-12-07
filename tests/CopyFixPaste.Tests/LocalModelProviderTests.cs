using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using CopyFixPaste.Configuration;
using CopyFixPaste.Core;
using CopyFixPaste.Services.Llm;

namespace CopyFixPaste.Tests;

/// <summary>The local provider against stubbed Ollama, llama.cpp and vLLM servers.</summary>
public class LocalModelProviderTests
{
    private const string Url = "http://127.0.0.1:8080";
    private const string LevelPrompt = "Fix the grammar.";
    private const string Text = "can you tell me what time it is?";

    private static string Chat(string content, string finish = "stop", string extra = "") =>
        $$"""{"choices":[{"index":0,"message":{"role":"assistant","content":{{JsonSerializer.Serialize(content)}}{{extra}}},"finish_reason":"{{finish}}"}]}""";

    private static string OllamaPs(params string[] names) =>
        $$"""{"models":[{{string.Join(",", names.Select(n => $$"""{"name":"{{n}}","model":"{{n}}","size":1,"expires_at":"2026-12-03T12:00:00Z"}"""))}}]}""";

    private static string Models(params string[] ids) =>
        $$"""{"object":"list","data":[{{string.Join(",", ids.Select(id => $$"""{"id":"{{id}}","object":"model","owned_by":"llamacpp"}"""))}}]}""";

    private static HttpResponseMessage Status(HttpStatusCode status) => StubHandler.Json(status, """{"error":{"message":"no"}}""");

    /// <summary>A server that answers the two list requests and the chat request. A null list means "404".</summary>
    private static StubHandler Server(string? ollamaPs = null, string? models = null, Func<string, HttpResponseMessage>? chat = null) =>
        new(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/ps" => ollamaPs is null ? Status(HttpStatusCode.NotFound) : StubHandler.Json(HttpStatusCode.OK, ollamaPs),
            "/v1/models" => models is null ? Status(HttpStatusCode.NotFound) : StubHandler.Json(HttpStatusCode.OK, models),
            "/v1/chat/completions" => chat is null ? StubHandler.Json(HttpStatusCode.OK, Chat("Fixed text")) : chat(ModelOf(request)),
            _ => Status(HttpStatusCode.NotFound),
        });

    private static string ModelOf(HttpRequestMessage request)
    {
        using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
        return body.RootElement.GetProperty("model").GetString()!;
    }

    private static Task<LlmResult> Rewrite(StubHandler server, string url = Url, string preferredModel = "") =>
        new ProviderRouter(new MemoryCredentialStore(), server).ProcessAsync(Text, LevelPrompt,
            new Settings { LlmProvider = Providers.Local, LocalUrl = url, LocalModel = preferredModel }, CancellationToken.None);

    private static IEnumerable<RecordedRequest> ChatRequests(StubHandler server) => server.Requests.Where(r => r.Method == HttpMethod.Post);

    private static string[] ChatModels(StubHandler server) => ChatRequests(server).Select(r =>
    {
        using var body = JsonDocument.Parse(r.Body);
        return body.RootElement.GetProperty("model").GetString()!;
    }).ToArray();

    [Fact]
    public async Task Ollama_uses_the_running_model_and_sends_nothing_that_changes_the_server()
    {
        var server = Server(ollamaPs: OllamaPs("qwen3:latest"));

        var result = await Rewrite(server);

        Assert.True(result.IsSuccess, result.Failure.ToString());
        Assert.Equal("Fixed text", result.Text);
        Assert.Equal([$"GET {Url}/api/ps", $"POST {Url}/v1/chat/completions"], server.Requests.Select(r => $"{r.Method} {r.Uri}"));

        using var body = JsonDocument.Parse(Assert.Single(ChatRequests(server)).Body);
        var root = body.RootElement;
        // Exactly these fields: no keep_alive and no options, so Ollama's own settings stay in force.
        Assert.Equal(["messages", "model", "reasoning_effort", "stream"], root.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal("qwen3:latest", root.GetProperty("model").GetString());
        Assert.False(root.GetProperty("stream").GetBoolean());
        Assert.Equal("none", root.GetProperty("reasoning_effort").GetString());

        var messages = root.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal(["system", "user"], messages.Select(m => m.GetProperty("role").GetString()));
        Assert.Equal(PromptFormat.SystemPrompt(LevelPrompt), messages[0].GetProperty("content").GetString());
        Assert.DoesNotContain(Text, messages[0].GetProperty("content").GetString());
        Assert.Equal(PromptFormat.UserMessage(Text), messages[1].GetProperty("content").GetString());
    }

    [Fact]
    public async Task Llama_cpp_and_vllm_model_comes_from_the_openai_list()
    {
        var server = Server(models: Models("A-qwen36-35b-a3b"));

        var result = await Rewrite(server);

        Assert.True(result.IsSuccess, result.Failure.ToString());
        using var body = JsonDocument.Parse(Assert.Single(ChatRequests(server)).Body);
        var root = body.RootElement;
        Assert.Equal(["chat_template_kwargs", "messages", "model", "stream"], root.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal("A-qwen36-35b-a3b", root.GetProperty("model").GetString());
        Assert.False(root.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
    }

    [Fact]
    public async Task Models_that_a_router_has_not_loaded_are_skipped()
    {
        var models = """
        {"object":"list","data":[
          {"id":"asleep","status":{"value":"unloaded"}},
          {"id":"still-loading","status":{"value":"loading"}},
          {"id":"awake","status":{"value":"loaded"}}]}
        """;
        var server = Server(models: models);

        await Rewrite(server);

        Assert.Equal(["awake"], ChatModels(server));
    }

    [Fact]
    public async Task No_running_model_is_reported_and_nothing_is_sent()
    {
        var server = Server(ollamaPs: OllamaPs());

        var result = await Rewrite(server);

        Assert.Equal(LlmFailure.NoModelRunning, result.Failure);
        Assert.Equal($"No model is running at {Url}. Start one and try again.", result.UserMessage);
        Assert.Empty(ChatRequests(server));
    }

    [Fact]
    public async Task Server_that_does_not_answer_is_reported_as_no_model_running()
    {
        var server = new StubHandler(_ => throw new HttpRequestException("connection refused"));

        var result = await Rewrite(server);

        Assert.Equal(LlmFailure.NoModelRunning, result.Failure);
        Assert.Empty(ChatRequests(server));
    }

    [Theory]
    [InlineData("second", "second")]
    [InlineData("SECOND", "second")]          // compared without case
    [InlineData("third", "third:latest")]     // Ollama's default tag
    public async Task Preferred_model_is_used_when_it_is_running(string preferred, string expected)
    {
        var server = Server(ollamaPs: OllamaPs("first", "second", "third:latest"));

        await Rewrite(server, preferredModel: preferred);

        Assert.Equal([expected], ChatModels(server));
    }

    [Fact]
    public async Task Preferred_model_that_is_not_running_is_never_named()
    {
        var server = Server(ollamaPs: OllamaPs("first", "second"));

        var result = await Rewrite(server, preferredModel: "llama3");

        Assert.True(result.IsSuccess);
        Assert.Equal(["first"], ChatModels(server));
        Assert.DoesNotContain(server.Requests, r => r.Body.Contains("llama3") || r.Uri.ToString().Contains("llama3"));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.NotImplemented)]
    public async Task Next_running_model_is_tried_when_one_cannot_chat(HttpStatusCode rejection)
    {
        var server = Server(models: Models("embedder", "chat"),
            chat: model => model == "embedder" ? Status(rejection) : StubHandler.Json(HttpStatusCode.OK, Chat("Fixed text")));

        var result = await Rewrite(server);

        Assert.Equal("Fixed text", result.Text);
        Assert.Equal(["embedder", "chat"], ChatModels(server));
    }

    [Fact]
    public async Task Running_model_that_cannot_chat_is_named()
    {
        var server = Server(models: Models("embedder"), chat: _ => Status(HttpStatusCode.BadRequest));

        var result = await Rewrite(server);

        Assert.Equal(LlmFailure.ModelNotUsable, result.Failure);
        Assert.Equal("The running model (embedder) can't rewrite text. Load a chat model and try again.", result.UserMessage);
    }

    [Fact]
    public async Task Model_that_is_still_loading_is_reported()
    {
        var server = Server(models: Models("big"), chat: _ => Status(HttpStatusCode.ServiceUnavailable));

        var result = await Rewrite(server);

        Assert.Equal(LlmFailure.ModelLoading, result.Failure);
        Assert.Equal($"The model at {Url} is still loading. Try again shortly.", result.UserMessage);
    }

    [Fact]
    public async Task Thoughts_are_not_part_of_the_result()
    {
        var withThoughts = Chat("<think>\nThe user wants grammar fixed.\n</think>\n\nFixed text", extra: ",\"reasoning_content\":\"hidden thoughts\",\"reasoning\":\"more\"");
        var server = Server(models: Models("reasoner"), chat: _ => StubHandler.Json(HttpStatusCode.OK, withThoughts));

        var result = await Rewrite(server);

        Assert.Equal("Fixed text", result.Text);
    }

    [Fact]
    public async Task Output_limit_is_not_success()
    {
        var server = Server(models: Models("m"), chat: _ => StubHandler.Json(HttpStatusCode.OK, Chat("partial", finish: "length")));

        var result = await Rewrite(server);

        Assert.Equal(LlmFailure.Incomplete, result.Failure);
        Assert.Null(result.Text);
    }

    [Theory]
    [InlineData("http://127.0.0.1:8080/v1")]
    [InlineData("http://127.0.0.1:8080/v1/")]
    [InlineData("http://127.0.0.1:8080/")]
    public async Task Url_with_a_trailing_slash_or_v1_works(string configured)
    {
        var server = Server(models: Models("m"));

        var result = await Rewrite(server, url: configured);

        Assert.True(result.IsSuccess, result.Failure.ToString());
        Assert.Equal([$"{Url}/api/ps", $"{Url}/v1/models", $"{Url}/v1/chat/completions"], server.Requests.Select(r => r.Uri.ToString()));
    }

    [Fact]
    public async Task Check_connection_names_the_running_models_without_using_one()
    {
        var server = Server(ollamaPs: OllamaPs("first", "second"));
        var router = new ProviderRouter(new MemoryCredentialStore(), server);
        var settings = new Settings { LlmProvider = Providers.Local, LocalUrl = Url, LocalModel = "second" };

        var check = await router.CheckAsync(settings, null, CancellationToken.None);

        Assert.True(check.Success);
        Assert.Equal("Running: first, second. CopyFixPaste will use second.", check.Message);
        Assert.Empty(ChatRequests(server));
    }

    [Fact]
    public async Task Check_connection_says_when_no_model_is_running()
    {
        var router = new ProviderRouter(new MemoryCredentialStore(), new StubHandler(_ => throw new HttpRequestException("refused")));

        var check = await router.CheckAsync(new Settings { LlmProvider = Providers.Local, LocalUrl = Url }, null, CancellationToken.None);

        Assert.False(check.Success);
        Assert.Equal($"No model is running at {Url}. Start one and try again.", check.Message);
    }

    /// <summary>
    /// Windows resolves "localhost" to ::1 first and takes two seconds to report a refused connection.
    /// The app's HTTP client must reach a server that listens on 127.0.0.1 only without that delay.
    /// </summary>
    [Fact]
    public async Task Localhost_reaches_an_ipv4_only_server_without_the_two_second_delay()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        var serving = ServeOnceAsync(listener);
        using var http = ProviderRouter.CreateHttpClient();

        var clock = Stopwatch.StartNew();
        var body = await http.GetStringAsync($"http://localhost:{((IPEndPoint)listener.LocalEndpoint).Port}/");

        Assert.Equal("ok", body);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1), $"took {clock.Elapsed}");
        await serving;
    }

    [Fact]
    public async Task Localhost_still_reaches_an_ipv6_only_server()
    {
        using var listener = new TcpListener(IPAddress.IPv6Loopback, 0);
        var serving = ServeOnceAsync(listener);
        using var http = ProviderRouter.CreateHttpClient();

        var body = await http.GetStringAsync($"http://localhost:{((IPEndPoint)listener.LocalEndpoint).Port}/");

        Assert.Equal("ok", body);
        await serving;
    }

    private static Task ServeOnceAsync(TcpListener listener)
    {
        listener.Start();
        return Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            using var reader = new StreamReader(stream, leaveOpen: true);
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync())) { } // the request head ends with an empty line
            await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"u8.ToArray());
        });
    }
}
