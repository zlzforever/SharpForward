using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace SharpForward.Tests;

/// <summary>
/// 通过 WebApplicationFactory 端到端验证代理路由的请求转发、头部过滤和错误处理行为。
/// 使用自定义主 HttpMessageHandler 捕获代理发出的上游请求，不依赖真实网络。
/// </summary>
public sealed class ProxyIntegrationTests
{
    /// <summary>
    /// 验证带 Content-Length 的 POST 只转发一次 Content-Length 和 Content-Type，并完整传输请求体。
    /// </summary>
    [Fact]
    public async Task PostWithContentLength_ForwardsSingleContentHeadersAndBody()
    {
        var handler = new CaptureHandler();
        using var factory = CreateFactory(handler);
        using var client = factory.CreateClient();
        using var content = new StringContent("{\"hello\":\"world\"}", Encoding.UTF8, "application/json");

        using var response = await client.PostAsync("/s1/upstream.test/p/post", content);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var captured = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, captured.Method);
        Assert.Equal(new[] { "17" }, captured.ContentHeaders!["Content-Length"]);
        Assert.Equal(new[] { "application/json; charset=utf-8" }, captured.ContentHeaders["Content-Type"]);
        Assert.Equal("{\"hello\":\"world\"}", captured.Body);
    }

    /// <summary>
    /// 验证没有 Content-Length 的 chunked 请求仍会完整转发请求体。
    /// </summary>
    [Fact]
    public async Task PostWithoutContentLength_ForwardsRequestBody()
    {
        var handler = new CaptureHandler();
        using var factory = CreateFactory(handler);
        using var client = factory.CreateClient();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("chunked-body"));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/s1/upstream.test/p/chunk")
        {
            Content = new StreamContent(stream)
        };
        request.Headers.TransferEncodingChunked = true;

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var captured = Assert.Single(handler.Requests);
        Assert.Equal("chunked-body", captured.Body);
        Assert.False(captured.ContentHeaders!.ContainsKey("Content-Length"));
    }

    /// <summary>
    /// 验证路径后缀和查询字符串按原始形式转发到上游。
    /// </summary>
    [Fact]
    public async Task GetWithEncodedPathAndQuery_PreservesOriginalTarget()
    {
        var handler = new CaptureHandler();
        using var factory = CreateFactory(handler);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(
            "/s1/upstream.test/p/a%2Fb?q=a%20b");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var captured = Assert.Single(handler.Requests);
        Assert.Equal(
            "http://upstream.test/a%2Fb?q=a%20b",
            captured.Uri.OriginalString);
    }

    /// <summary>
    /// 验证非法 service 主机返回 400，而不是由全局异常处理器返回 500。
    /// </summary>
    [Fact]
    public async Task InvalidService_ReturnsBadRequest()
    {
        var handler = new CaptureHandler();
        using var factory = CreateFactory(handler);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/s1/bad%20host/p/x");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(handler.Requests);
    }

    /// <summary>
    /// 验证非法 Content-Type 不会被本地解析成 500，而是原样转发给上游。
    /// </summary>
    [Fact]
    public async Task InvalidContentType_ForwardsWithoutServerError()
    {
        var handler = new CaptureHandler();
        using var factory = CreateFactory(handler);
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/s1/upstream.test/p/badct");
        var content = new StringContent("abc");
        content.Headers.Remove("Content-Type");
        content.Headers.TryAddWithoutValidation("Content-Type", "invalid");
        request.Content = content;

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var captured = Assert.Single(handler.Requests);
        Assert.Equal(new[] { "invalid" }, captured.ContentHeaders!["Content-Type"]);
    }

    /// <summary>
    /// 验证上游在返回响应头后失败时，代理会清理旧响应头并返回干净的 502。
    /// </summary>
    [Fact]
    public async Task UpstreamFailsAfterHeaders_ReturnsCleanBadGateway()
    {
        var handler = new CaptureHandler
        {
            ResponseFactory = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new FaultingContent()
            }
        };
        using var factory = CreateFactory(handler);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/s1/upstream.test/p/early");

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal("Bad Gateway", await response.Content.ReadAsStringAsync());
        Assert.NotEqual(100, response.Content.Headers.ContentLength);
        Assert.False(response.Headers.Contains("X-Upstream"));
    }

    /// <summary>
    /// 验证请求体超过配置的 MaxRequestBodySizeBytes 时返回 413，不会向上游发起请求。
    /// </summary>
    [Fact]
    public async Task RequestBodyExceedingConfiguredLimit_ReturnsPayloadTooLarge()
    {
        var handler = new CaptureHandler();
        using var factory = CreateFactory(handler, new Dictionary<string, string?>
        {
            [ProxyOptions.MaxRequestBodySizeKey] = "10"
        });
        using var client = factory.CreateClient();
        using var content = new StringContent("12345678901234567890");

        using var response = await client.PostAsync("/s1/upstream.test/p/limit", content);

        Assert.Equal((HttpStatusCode)StatusCodes.Status413PayloadTooLarge, response.StatusCode);
        Assert.Empty(handler.Requests);
    }

    /// <summary>
    /// 验证上游响应体下载超过配置的超时时间时返回 504，而不是无限等待。
    /// </summary>
    [Fact]
    public async Task UpstreamBodyDownloadExceedsTimeout_ReturnsGatewayTimeout()
    {
        var handler = new CaptureHandler
        {
            ResponseFactory = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new SlowReadStream())
            }
        };
        using var factory = CreateFactory(handler, new Dictionary<string, string?>
        {
            [ProxyOptions.UpstreamTimeoutKey] = "1"
        });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/s1/upstream.test/p/slow-download");

        Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.Equal("Gateway Timeout", await response.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// 创建使用指定主 HttpMessageHandler 的 WebApplicationFactory。
    /// </summary>
    /// <param name="handler">用于捕获上游请求并生成模拟响应的主处理器。</param>
    /// <param name="settings">可选的启动配置覆盖项，用于测试超时等配置。</param>
    /// <returns>配置完成的应用工厂实例，调用方负责释放。</returns>
    private static WebApplicationFactory<Program> CreateFactory(
        CaptureHandler handler,
        IDictionary<string, string?>? settings = null)
    {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            if (settings is not null)
            {
                builder.ConfigureAppConfiguration((_, configuration) =>
                {
                    configuration.AddInMemoryCollection(settings);
                });
            }

            builder.ConfigureTestServices(services =>
            {
                services.AddHttpClient("upstream")
                    .ConfigurePrimaryHttpMessageHandler(() => handler);
            });
        });
    }

    /// <summary>
    /// 捕获代理发出的上游请求并支持自定义模拟响应。
    /// </summary>
    private sealed class CaptureHandler : HttpMessageHandler
    {
        public List<CapturedRequest> Requests { get; } = new();

        public Func<HttpRequestMessage, HttpResponseMessage>? ResponseFactory { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new CapturedRequest(
                request.Method,
                request.RequestUri!,
                request.Headers,
                request.Content?.Headers,
                body));

            return ResponseFactory?.Invoke(request)
                ?? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("ok", Encoding.UTF8, "text/plain")
                };
        }
    }

    /// <summary>
    /// 保存单次上游请求的方法、URI、头部和请求体快照。
    /// </summary>
    private sealed class CapturedRequest
    {
        public CapturedRequest(
            HttpMethod method,
            Uri uri,
            HttpHeaders headers,
            HttpContentHeaders? contentHeaders,
            string body)
        {
            Method = method;
            Uri = uri;
            Headers = CopyHeaders(headers);
            ContentHeaders = contentHeaders is null ? null : CopyHeaders(contentHeaders);
            Body = body;
        }

        public HttpMethod Method { get; }

        public Uri Uri { get; }

        public Dictionary<string, string[]> Headers { get; }

        public Dictionary<string, string[]>? ContentHeaders { get; }

        public string Body { get; }

        private static Dictionary<string, string[]> CopyHeaders(HttpHeaders headers)
        {
            return headers.ToDictionary(
                header => header.Key,
                header => header.Value.ToArray(),
                StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// 模拟上游响应体下载阻塞的流，读取时会等待并被取消令牌中断。
    /// </summary>
    private sealed class SlowReadStream : MemoryStream
    {
        public SlowReadStream() : base(new byte[16])
        {
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (Position >= Length)
            {
                return 0;
            }

            await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
            return await base.ReadAsync(buffer, cancellationToken);
        }

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken)
        {
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }
    }

    /// <summary>
    /// 模拟上游返回响应头后读取响应体失败的 HttpContent。
    /// </summary>
    private sealed class FaultingContent : HttpContent
    {
        public FaultingContent()
        {
            Headers.ContentLength = 100;
            Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            return Task.FromException(new IOException("upstream closed unexpectedly"));
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 100;
            return true;
        }
    }
}
