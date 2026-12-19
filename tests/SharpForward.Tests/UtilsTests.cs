using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Xunit;

namespace SharpForward.Tests;

/// <summary>
/// 验证代理辅助工具类的 URI 构建、头部过滤与错误响应写入行为。
/// 适用于在不启动完整服务器的情况下覆盖 Utils 的边界逻辑。
/// </summary>
public sealed class UtilsTests
{
    /// <summary>
    /// 验证原始路径中的百分号编码和查询字符串不会被二次解码或改写。
    /// </summary>
    [Fact]
    public void TryCreateUpstreamUri_PreservesEncodedPathAndQuery()
    {
        var context = CreateContext("/s1/upstream.test/p/a%2Fb/c%3Fd/e%23f/g%20h?q=a%20b");

        var result = Utils.TryCreateUpstreamUri("upstream.test", context, out var uri);

        Assert.True(result);
        Assert.Equal(
            "http://upstream.test/a%2Fb/c%3Fd/e%23f/g%20h?q=a%20b",
            uri!.OriginalString);
    }

    /// <summary>
    /// 验证编码后的点路径段不会被 Uri 规范化省略。
    /// </summary>
    [Fact]
    public void TryCreateUpstreamUri_PreservesEncodedDotSegments()
    {
        var context = CreateContext("/s1/upstream.test/p/a/%2e%2e/b");

        var result = Utils.TryCreateUpstreamUri("upstream.test", context, out var uri);

        Assert.True(result);
        Assert.Equal("http://upstream.test/a/%2e%2e/b", uri!.OriginalString);
    }

    /// <summary>
    /// 验证包含空白、userinfo、路径或非法端口的 service 会被拒绝。
    /// </summary>
    /// <param name="service">待校验的非法 service 字符串。</param>
    [Theory]
    [InlineData("bad host")]
    [InlineData("user@upstream.test")]
    [InlineData("upstream.test/path")]
    [InlineData("upstream.test:invalid")]
    public void TryCreateUpstreamUri_RejectsInvalidService(string service)
    {
        var context = CreateContext("/s1/upstream.test/p/x");

        Assert.False(Utils.TryCreateUpstreamUri(service, context, out _));
    }

    /// <summary>
    /// 验证请求方向的逐跳头以及 Connection 声明的扩展头不会被转发。
    /// </summary>
    [Fact]
    public void CreateProxyRequest_RemovesHopByHopHeadersDeclaredByConnection()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Headers["Connection"] = "X-Remove";
        context.Request.Headers["X-Remove"] = "secret";
        context.Request.Headers["TE"] = "trailers";
        context.Request.Headers["Trailer"] = "X-Trailer";
        context.Request.Headers["Keep-Alive"] = "timeout=5";
        context.Request.Headers["X-Keep"] = "yes";

        using var request = Utils.CreateProxyRequest(context, new Uri("http://upstream.test/hop"));

        Assert.False(request.Headers.Contains("Connection"));
        Assert.False(request.Headers.Contains("X-Remove"));
        Assert.False(request.Headers.Contains("TE"));
        Assert.False(request.Headers.Contains("Trailer"));
        Assert.False(request.Headers.Contains("Keep-Alive"));
        Assert.True(request.Headers.TryGetValues("X-Keep", out var keepValues));
        Assert.Equal("yes", Assert.Single(keepValues));
    }

    /// <summary>
    /// 验证响应方向的逐跳头、Connection 声明的扩展头和 Server 头不会返回给客户端。
    /// </summary>
    [Fact]
    public void CopyResponseHeaders_RemovesHopByHopAndConnectionHeaders()
    {
        using var upstreamResponse = new HttpResponseMessage(HttpStatusCode.OK);
        upstreamResponse.Headers.TryAddWithoutValidation("Connection", "X-Hop");
        upstreamResponse.Headers.TryAddWithoutValidation("X-Hop", "secret");
        upstreamResponse.Headers.TryAddWithoutValidation("TE", "trailers");
        upstreamResponse.Headers.TryAddWithoutValidation("Trailer", "X-Foo");
        upstreamResponse.Headers.TryAddWithoutValidation("Server", "upstream");
        upstreamResponse.Headers.TryAddWithoutValidation("X-Keep", "yes");
        var context = new DefaultHttpContext();

        Utils.CopyResponseHeaders(upstreamResponse, context.Response);

        Assert.False(context.Response.Headers.ContainsKey("Connection"));
        Assert.False(context.Response.Headers.ContainsKey("X-Hop"));
        Assert.False(context.Response.Headers.ContainsKey("TE"));
        Assert.False(context.Response.Headers.ContainsKey("Trailer"));
        Assert.False(context.Response.Headers.ContainsKey("Server"));
        Assert.Equal("yes", context.Response.Headers["X-Keep"].ToString());
    }

    /// <summary>
    /// 验证响应未开始时写入错误响应会清理已经复制的上游响应头和 Content-Length。
    /// </summary>
    [Fact]
    public async Task WriteErrorResponseAsync_ClearsCopiedHeadersBeforeWritingError()
    {
        var context = new DefaultHttpContext();
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.Headers["Content-Length"] = "100";
        context.Response.Headers["X-Upstream"] = "stale";
        var body = new MemoryStream();
        context.Response.Body = body;

        await Utils.WriteErrorResponseAsync(context, StatusCodes.Status502BadGateway, "Bad Gateway");

        Assert.Equal(StatusCodes.Status502BadGateway, context.Response.StatusCode);
        Assert.False(context.Response.Headers.ContainsKey("Content-Length"));
        Assert.False(context.Response.Headers.ContainsKey("X-Upstream"));
        Assert.Equal("text/plain; charset=utf-8", context.Response.ContentType);
        Assert.Equal("Bad Gateway", Encoding.UTF8.GetString(body.ToArray()));
    }

    /// <summary>
    /// 创建带原始 request-target 的 DefaultHttpContext 供 URI 构建测试使用。
    /// </summary>
    /// <param name="rawTarget">模拟客户端发送的原始 request-target。</param>
    /// <returns>包含 IHttpRequestFeature 特性的请求上下文。</returns>
    private static DefaultHttpContext CreateContext(string rawTarget)
    {
        var features = new FeatureCollection();
        features.Set<IHttpRequestFeature>(new RawTargetRequestFeature { RawTarget = rawTarget });
        var context = new DefaultHttpContext();
        context.Initialize(features);
        return context;
    }

    /// <summary>
    /// 仅提供 RawTarget 的测试请求特性实现，用于模拟 Kestrel 的原始请求目标。
    /// </summary>
    private sealed class RawTargetRequestFeature : IHttpRequestFeature
    {
        public string Protocol { get; set; } = "HTTP/1.1";
        public string Scheme { get; set; } = "http";
        public string Method { get; set; } = "GET";
        public string PathBase { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public string QueryString { get; set; } = string.Empty;
        public string RawTarget { get; set; } = string.Empty;
        public IHeaderDictionary Headers { get; set; } = new HeaderDictionary();
        public Stream Body { get; set; } = Stream.Null;
    }
}
