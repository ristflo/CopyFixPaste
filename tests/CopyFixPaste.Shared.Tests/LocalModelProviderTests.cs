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

    private static ProviderSettings Local(string url = Url, string preferredModel = "") =>
        new() { Default = ProviderIds.Local, Local = { Url = url, Model = preferredModel } };

    private static RewriteRequest Request(string preferredModel = "", ThinkingLevel thinking = ThinkingLevel.Default) =>
        new(Text, LevelPrompt, new RewriteSetup(ProviderIds.Local, preferredModel, thinking));

    private static Task<LlmResult> Rewrite(StubHandler server, string url = Url, string preferredModel = "",
        ThinkingLevel thinking = ThinkingLevel.Default) =>
        new ProviderRouter(new MemoryCredentialStore(), server).ProcessAsync(Request(preferredModel, thinking), Local(url, preferredModel),
            CancellationToken.None);

    private static IEnumerable<RecordedRequest> ChatRequests(StubHandler server) =>
        server.Requests.Where(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/v1/chat/completions");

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
        Assert.Equal([$"GET {Url}/api/ps", $"POST {Url}/api/show", $"POST {Url}/v1/chat/completions"], server.Requests.Select(r => $"{r.Method} {r.Uri}"));

        using var body = JsonDocument.Parse(Assert.Single(ChatRequests(server)).Body);
        var root = body.RootElement;
        // Exactly these fields: no keep_alive and no options, so Ollama's own settings stay in force.
        Assert.Equal(["messages", "model", "reasoning_effort", "stream"], root.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal("qwen3:latest", root.GetProperty("model").GetString());
        Assert.False(root.GetProperty("stream").GetBoolean());
        Assert.Equal("none", root.GetProperty("reasoning_effort").GetString());

        var messages = root.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal(["system", "user"], messages.Select(m => m.GetProperty("role").GetString()));
        Assert.Equal(PromptFormat.For(LevelPrompt, Text).SystemPrompt, messages[0].GetProperty("content").GetString());
        Assert.DoesNotContain(Text, messages[0].GetProperty("content").GetString());
        Assert.Equal(PromptFormat.For(LevelPrompt, Text).UserMessage, messages[1].GetProperty("content").GetString());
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

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "{}", nameof(LlmFailure.ModelListFailed))]
    [InlineData(HttpStatusCode.TooManyRequests, "{}", nameof(LlmFailure.ModelListFailed))]
    [InlineData(HttpStatusCode.Unauthorized, "{}", nameof(LlmFailure.ModelListFailed))]
    [InlineData(HttpStatusCode.Found, "", nameof(LlmFailure.ModelListFailed))]
    [InlineData(HttpStatusCode.OK, "<html>", nameof(LlmFailure.ModelListFailed))]
    [InlineData(HttpStatusCode.OK, """{"error":"busy"}""", nameof(LlmFailure.ModelListFailed))]
    [InlineData(HttpStatusCode.ServiceUnavailable, "{}", nameof(LlmFailure.ModelLoading))]
    public async Task Without_Ollama_s_running_list_no_installed_model_is_used(HttpStatusCode status, string body, string expected)
    {
        // Ollama's /v1/models names installed models too; a request for one that isn't running would load it.
        var server = new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/ps" => StubHandler.Json(status, body),
            "/v1/models" => StubHandler.Json(HttpStatusCode.OK, """{"object":"list","data":[{"id":"asleep","owned_by":"library"}]}"""),
            _ => StubHandler.Json(HttpStatusCode.OK, Chat("Fixed text")),
        });

        var result = await Rewrite(server);

        Assert.Equal(Enum.Parse<LlmFailure>(expected), result.Failure);
        Assert.Equal("/api/ps", Assert.Single(server.Requests).Uri.AbsolutePath);
        Assert.Empty(await new ProviderRouter(new MemoryCredentialStore(), server).ListLocalModelsAsync(Url, CancellationToken.None));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.MethodNotAllowed)]
    [InlineData(HttpStatusCode.NotImplemented)]
    public async Task A_server_without_Ollama_s_list_is_asked_for_the_OpenAI_one(HttpStatusCode status)
    {
        var server = new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/v1/models" => StubHandler.Json(HttpStatusCode.OK, Models("qwen36")),
            "/v1/chat/completions" => StubHandler.Json(HttpStatusCode.OK, Chat("Fixed text")),
            _ => Status(status),
        });

        Assert.True((await Rewrite(server)).IsSuccess);
        Assert.DoesNotContain(server.Requests, r => r.Uri.Query.Contains("autoload", StringComparison.Ordinal)); // only for a router
    }

    [Fact]
    public async Task A_router_is_told_not_to_load_a_model_that_is_gone_by_now()
    {
        const string List = """{"data":[{"id":"first","status":{"value":"loaded"}},{"id":"second","status":{"value":"loaded"}},{"id":"asleep","status":{"value":"unloaded"}}]}""";
        var server = Server(models: List, chat: _ => StubHandler.Json(HttpStatusCode.BadRequest,
            """{"error":{"code":400,"message":"model is not loaded","type":"invalid_request_error"}}"""));

        var result = await Rewrite(server);

        Assert.Equal(LlmFailure.NoModelRunning, result.Failure);
        Assert.Equal(["first", "second"], ChatModels(server));
        Assert.All(ChatRequests(server), r => Assert.Equal("?autoload=false", r.Uri.Query));
        var props = server.Requests.Where(r => r.Uri.Query.Contains("model=", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, props.Count);
        Assert.All(props, r => Assert.EndsWith("&autoload=false", r.Uri.Query, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("vllm")]
    [InlineData("llamacpp")]
    public async Task A_cached_beginning_does_not_make_a_whole_prompt_look_cut(string owner)
    {
        var list = """{"object":"list","data":[{"id":"q","owned_by":"OWNER","max_model_len":4096}]}""".Replace("OWNER", owner);
        var answer = Chat("Fixed text").TrimEnd('}') + ",\"usage\":{\"prompt_tokens\":2000,\"completion_tokens\":10,\"total_tokens\":2010," +
                     "\"prompt_tokens_details\":{\"cached_tokens\":1800}}}";
        var server = Server(models: list, chat: _ => StubHandler.Json(HttpStatusCode.OK, answer));

        Assert.True((await Rewrite(server)).IsSuccess);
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
        Assert.Equal(["/api/ps", "/v1/models", "/props", "/props", "/v1/chat/completions"], server.Requests.Select(r => r.Uri.AbsolutePath));
        Assert.All(server.Requests, r => Assert.StartsWith(Url, r.Uri.AbsoluteUri));
    }

    [Fact]
    public async Task Check_connection_names_the_running_models_without_using_one()
    {
        var server = Server(ollamaPs: OllamaPs("first", "second"));
        var router = new ProviderRouter(new MemoryCredentialStore(), server);
        var check = await router.CheckAsync(ProviderIds.Local, Local(Url, "second"), null, CancellationToken.None);

        Assert.True(check.Success);
        Assert.Equal("Running: first, second. CopyFixPaste will use second.", check.Message);
        Assert.Empty(ChatRequests(server));
    }

    [Fact]
    public async Task Check_connection_says_when_no_model_is_running()
    {
        var router = new ProviderRouter(new MemoryCredentialStore(), new StubHandler(_ => throw new HttpRequestException("refused")));

        var check = await router.CheckAsync(ProviderIds.Local, Local(), null, CancellationToken.None);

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

    // ---------------- Thinking ----------------

    [Theory]
    [InlineData(nameof(ThinkingLevel.Low), "low")]
    [InlineData(nameof(ThinkingLevel.High), "high")]
    public async Task Ollama_thinking_levels_become_reasoning_effort(string level, string effort)
    {
        var thinking = Enum.Parse<ThinkingLevel>(level);
        var server = Server(ollamaPs: OllamaPs("qwen3:latest"));

        await Rewrite(server, thinking: thinking);

        using var body = JsonDocument.Parse(Assert.Single(ChatRequests(server)).Body);
        Assert.Equal(["messages", "model", "reasoning_effort", "stream"], body.RootElement.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(effort, body.RootElement.GetProperty("reasoning_effort").GetString());
    }

    [Fact]
    public async Task Ollama_thinking_off_is_what_default_sends()
    {
        var server = Server(ollamaPs: OllamaPs("qwen3:latest"));

        await Rewrite(server, thinking: ThinkingLevel.Off);

        using var body = JsonDocument.Parse(Assert.Single(ChatRequests(server)).Body);
        Assert.Equal("none", body.RootElement.GetProperty("reasoning_effort").GetString());
    }

    [Fact]
    public async Task Openai_compatible_thinking_levels_turn_thinking_on_with_that_effort()
    {
        var server = Server(models: Models("qwen36"));

        await Rewrite(server, thinking: ThinkingLevel.Medium);

        using var body = JsonDocument.Parse(Assert.Single(ChatRequests(server)).Body);
        var root = body.RootElement;
        Assert.Equal("medium", root.GetProperty("reasoning_effort").GetString());
        Assert.True(root.GetProperty("chat_template_kwargs").GetProperty("enable_thinking").GetBoolean());
    }

    // ---------------- Never a partial result ----------------

    [Fact]
    public async Task A_truncated_llama_cpp_response_is_incomplete()
    {
        var server = Server(models: Models("small"), chat: _ => StubHandler.Json(HttpStatusCode.OK,
            Chat("Fixed text").Replace("\"choices\"", "\"truncated\":true,\"choices\"", StringComparison.Ordinal)));

        var result = await Rewrite(server);

        Assert.Equal(LlmFailure.Incomplete, result.Failure);
        Assert.Contains("Nothing was changed", result.UserMessage);
    }

    [Fact]
    public async Task A_prompt_over_the_context_is_refused_without_trying_another_model()
    {
        var server = Server(models: Models("small", "other"), chat: _ => StubHandler.Json(HttpStatusCode.BadRequest,
            """{"error":{"code":400,"message":"the request exceeds the available context size, try increasing it","type":"exceed_context_size_error"}}"""));

        var result = await Rewrite(server);

        Assert.Equal(LlmFailure.Incomplete, result.Failure);
        Assert.Single(ChatRequests(server));
    }

    [Fact]
    public async Task Context_size_comes_from_ollama_ps()
    {
        var ps = """{"models":[{"name":"qwen3:latest","model":"qwen3:latest","size":1,"context_length":8192}]}""";
        var server = Server(ollamaPs: ps);
        var router = new ProviderRouter(new MemoryCredentialStore(), server);

        var limit = await router.GetContextLimitAsync(Request(), Local(), CancellationToken.None);

        Assert.Equal(new ContextLimit("qwen3:latest", Tokens: 8192), limit);
        Assert.Empty(ChatRequests(server));
    }

    [Fact]
    public async Task Context_size_of_llama_cpp_comes_from_props_and_is_asked_once()
    {
        var server = new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/v1/models" => StubHandler.Json(HttpStatusCode.OK, Models("qwen36")),
            "/props" => StubHandler.Json(HttpStatusCode.OK, """{"default_generation_settings":{"n_ctx":4096},"total_slots":1}"""),
            _ => Status(HttpStatusCode.NotFound),
        });
        var router = new ProviderRouter(new MemoryCredentialStore(), server);

        var first = await router.GetContextLimitAsync(Request(), Local(), CancellationToken.None);
        var second = await router.GetContextLimitAsync(Request(), Local(), CancellationToken.None);

        Assert.Equal(4096, first!.Tokens);
        Assert.Equal(first, second);
        Assert.Single(server.Requests, r => r.Uri.AbsolutePath == "/props");
        Assert.All(server.Requests, r => Assert.Equal(HttpMethod.Get, r.Method)); // only reads
    }

    [Fact]
    public async Task Context_size_of_vllm_comes_from_its_model_list()
    {
        var models = """{"object":"list","data":[{"id":"qwen36","object":"model","max_model_len":32768}]}""";
        var router = new ProviderRouter(new MemoryCredentialStore(), Server(models: models));

        var limit = await router.GetContextLimitAsync(Request(), Local(), CancellationToken.None);

        Assert.Equal(32768, limit!.Tokens);
    }

    [Fact]
    public async Task An_unknown_context_size_is_null()
    {
        var router = new ProviderRouter(new MemoryCredentialStore(), Server(models: Models("qwen36")));

        Assert.Null(await router.GetContextLimitAsync(Request(), Local(), CancellationToken.None));
    }

    // ---------------- Review fixes: every model that answers fits, Ollama's loaded context, thinking refused ----------------

    private static string OllamaPsWithContext(params (string Name, int Context)[] models) =>
        $$"""{"models":[{{string.Join(",", models.Select(m => $$"""{"name":"{{m.Name}}","model":"{{m.Name}}","size":1,"context_length":{{m.Context}}}"""))}}]}""";

    private static RewriteRequest LongRequest(int characters) =>
        new(new string('x', characters), LevelPrompt, new RewriteSetup(ProviderIds.Local, "", ThinkingLevel.Default));

    [Fact]
    public async Task A_smaller_first_model_after_preflight_does_not_receive_the_text()
    {
        int lists = 0;
        var server = new StubHandler(r => r.RequestUri!.AbsolutePath == "/api/ps"
            ? StubHandler.Json(HttpStatusCode.OK, OllamaPsWithContext(("chat", ++lists == 1 ? 8192 : 2048)))
            : Status(HttpStatusCode.NotFound));
        var router = new ProviderRouter(new MemoryCredentialStore(), server);
        var request = LongRequest(7000);

        Assert.True(ContextBudget.Check(request, await router.GetContextLimitAsync(request, Local(), CancellationToken.None))!.Fits);
        var result = await router.ProcessAsync(request, Local(), CancellationToken.None);

        Assert.Equal(LlmFailure.Incomplete, result.Failure);
        Assert.Empty(ChatRequests(server));
    }

    [Fact]
    public async Task A_running_model_too_small_for_the_text_gets_nothing_when_the_first_cannot_chat()
    {
        var server = Server(ollamaPs: OllamaPsWithContext(("embed", 8192), ("chat", 2048)),
            chat: model => model == "embed"
                ? StubHandler.Json(HttpStatusCode.BadRequest, """{"error":"\"embed\" does not support chat"}""")
                : StubHandler.Json(HttpStatusCode.OK, Chat("cut")));
        var router = new ProviderRouter(new MemoryCredentialStore(), server);
        var request = LongRequest(7000);

        Assert.True(ContextBudget.Check(request, await router.GetContextLimitAsync(request, Local(), CancellationToken.None))!.Fits);
        var result = await router.ProcessAsync(request, Local(), CancellationToken.None);

        Assert.Equal(LlmFailure.Incomplete, result.Failure);
        Assert.Equal(["embed"], ChatModels(server)); // nothing went to "chat"
    }

    [Fact]
    public async Task The_coordinator_writes_and_pastes_nothing_when_no_running_model_fits()
    {
        var server = Server(ollamaPs: OllamaPsWithContext(("embed", 8192), ("chat", 2048)),
            chat: model => model == "embed"
                ? StubHandler.Json(HttpStatusCode.BadRequest, """{"error":"\"embed\" does not support chat"}""")
                : StubHandler.Json(HttpStatusCode.OK, Chat("cut")));
        var text = new string('x', 7000);
        var clipboard = new FakeClipboard("OLD");
        var env = new FakeEnvironment();
        var source = env.Foreground!.Window;
        var capture = new FakeCapture(() => new CaptureResult(CaptureFailure.None, text, clipboard.Copy(text), source, "Code - Insiders"));
        var config = AppConfig.CreateDefault();
        config.Providers.Local.Url = Url;
        var coordinator = new OperationCoordinator(clipboard, capture, new ProviderRouter(new MemoryCredentialStore(), server), new FakeUi(),
            () => config, new ResultPaster(env, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100)));
        int writes = clipboard.Writes;

        await coordinator.RunAsync(new OperationRequest(CaptureSource.Selection));

        Assert.Equal(writes, clipboard.Writes);
        Assert.Empty(env.Pastes);
        Assert.DoesNotContain("chat", ChatModels(server));
    }

    [Theory]
    [InlineData("\"parameters\":\"temperature 0.7\\nnum_ctx 4096\",", 4096)]
    [InlineData("\"parameters\":\"num_ctx                        8192\",", 8192)]
    [InlineData("", 4096)] // no num_ctx: Ollama's default
    public async Task Without_context_length_in_ps_Ollama_s_loaded_context_comes_from_show(string parameters, int expected)
    {
        var show = "{" + parameters + "\"model_info\":{\"general.architecture\":\"llama\",\"llama.context_length\":131072}}";
        var server = new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/ps" => StubHandler.Json(HttpStatusCode.OK, OllamaPs("llama3:latest")),
            "/api/show" => StubHandler.Json(HttpStatusCode.OK, show),
            _ => Status(HttpStatusCode.NotFound),
        });
        var router = new ProviderRouter(new MemoryCredentialStore(), server);

        var limit = await router.GetContextLimitAsync(Request(), Local(), CancellationToken.None);

        Assert.Equal(expected, limit!.Tokens);
        Assert.DoesNotContain(server.Requests, r => r.Body.Contains("num_ctx", StringComparison.Ordinal)); // never sent
    }

    [Fact]
    public async Task A_model_that_refuses_thinking_gets_the_request_once_more_without_it()
    {
        int chats = 0;
        var server = new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/ps" => StubHandler.Json(HttpStatusCode.OK, OllamaPs("plain", "other")),
            "/v1/chat/completions" when chats++ == 0 =>
                StubHandler.Json(HttpStatusCode.BadRequest, """{"error":"\"plain\" does not support thinking"}"""),
            "/v1/chat/completions" => StubHandler.Json(HttpStatusCode.OK, Chat("Fixed text")),
            _ => Status(HttpStatusCode.NotFound),
        });
        var router = new ProviderRouter(new MemoryCredentialStore(), server);

        var result = await router.ProcessAsync(Request("plain", ThinkingLevel.High), Local(Url, "plain"), CancellationToken.None);
        var again = await router.ProcessAsync(Request("plain", ThinkingLevel.High), Local(Url, "plain"), CancellationToken.None);

        Assert.Equal("Fixed text", result.Text);
        Assert.Equal("Fixed text", again.Text);
        var bodies = ChatRequests(server).Select(r => JsonElement.Parse(r.Body)).ToList();
        Assert.Equal(["plain", "plain", "plain"], bodies.Select(b => b.GetProperty("model").GetString()));
        Assert.Equal("high", bodies[0].GetProperty("reasoning_effort").GetString());
        Assert.False(bodies[1].TryGetProperty("reasoning_effort", out _));
        Assert.False(bodies[2].TryGetProperty("reasoning_effort", out _)); // remembered for the session
    }

    [Fact]
    public async Task A_vllm_context_error_is_incomplete_and_not_passed_on()
    {
        var server = Server(models: Models("small", "other"), chat: _ => StubHandler.Json(HttpStatusCode.BadRequest,
            """{"object":"error","message":"This model's maximum context length is 4096 tokens. However, you requested 9000 tokens.","type":"BadRequestError","code":400}"""));

        var result = await Rewrite(server);

        Assert.Equal(LlmFailure.Incomplete, result.Failure);
        Assert.Single(ChatRequests(server));
    }

    [Fact]
    public async Task A_prompt_that_filled_the_known_context_is_incomplete()
    {
        var ps = OllamaPsWithContext(("qwen3:latest", 4096));
        var cut = Chat("Fixed text").TrimEnd('}') + ",\"usage\":{\"prompt_tokens\":4000,\"completion_tokens\":5}}";
        var server = Server(ollamaPs: ps, chat: _ => StubHandler.Json(HttpStatusCode.OK, cut));

        var result = await Rewrite(server);

        Assert.Equal(LlmFailure.Incomplete, result.Failure);
    }
}
