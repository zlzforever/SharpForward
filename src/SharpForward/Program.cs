using Microsoft.Extensions.Logging.Console;
using SharpForward;

Console.WriteLine("""

                                                                          
                   _____ _               _____                         _ 
                  |   __| |_ ___ ___ ___|   __|___ ___ _ _ _ ___ ___ _| |
                  |__   |   | .'|  _| . |   __| . |  _| | | | .'|  _| . |
                  |_____|_|_|__,|_| |  _|__|  |___|_| |_____|__,|_| |___|
                                    |_|   v1.0
                  """);
var builder = WebApplication.CreateSlimBuilder(args);
// 配置Kestrel以提高性能
builder.WebHost.ConfigureKestrel((_, serverOptions) =>
{
    var configuredOptions = ProxyOptions.Load(builder.Configuration);
    serverOptions.AllowSynchronousIO = false; // 禁用同步IO
    serverOptions.Limits.MaxRequestBodySize = configuredOptions.MaxRequestBodySizeBytes; // 请求体大小上限，null 表示不限制
    serverOptions.AddServerHeader = false; // 不返回 Kestrel 默认 Server 头
}).UseUrls("http://*:9838");
builder.Services.AddSingleton(serviceProvider =>
    ProxyOptions.Load(serviceProvider.GetRequiredService<IConfiguration>()));
// 使用固定客户端名称，复用 IHttpClientFactory 池化的 HttpMessageHandler
const string upstreamClientName = "upstream";
builder.Services.AddHttpClient(upstreamClientName, client =>
{
    // 上游超时由请求级 CancellationToken 统一控制，避免默认超时无法覆盖响应体下载阶段
    client.Timeout = Timeout.InfiniteTimeSpan;
});
builder.Logging.AddSimpleConsole(options =>
{
    options.IncludeScopes = false; // 是否包含日志作用域
    options.SingleLine = true; // 是否单行输出（默认true）
    options.TimestampFormat = "yyyy-MM-dd HH:mm:ss "; // 自定义时间戳格式
    options.UseUtcTimestamp = false; // 是否使用UTC时间
    options.ColorBehavior = LoggerColorBehavior.Enabled; // 启用颜色
});
builder.Logging.SetMinimumLevel(LogLevel.Information) // 为指定命名空间/类别设置级别
    .AddFilter("System.Net", LogLevel.Warning)
    .AddFilter("Microsoft.AspNetCore", LogLevel.Warning); // Microsoft 所有命名空间：Warning+; // 生产环境减少日志
var app = builder.Build();
var proxyOptions = app.Services.GetRequiredService<ProxyOptions>();
// 中间件：异常处理
app.UseExceptionHandler(exceptionHandlerApp =>
{
    exceptionHandlerApp.Run(async context =>
    {
        await Utils.WriteErrorResponseAsync(
            context,
            StatusCodes.Status500InternalServerError,
            "Proxy error occurred");
    });
});
// 核心代理路由
app.Map("/s1/{service}/p/{**path}", async context =>
{
    var request = context.Request;
    var service = request.RouteValues["service"]?.ToString();
    if (string.IsNullOrEmpty(service) || !Utils.TryCreateUpstreamUri(service, context, out var targetUri))
    {
        ProxyLog.InvalidProxyTarget(app.Logger, request.Method, request.Path, request.QueryString);
        await Utils.WriteErrorResponseAsync(
            context,
            StatusCodes.Status400BadRequest,
            "Invalid proxy target");
        return;
    }

    // Content-Length 已知且超过上限时直接拒绝，避免无意义地连接上游和读取请求体。
    if (proxyOptions.MaxRequestBodySizeBytes is { } maxRequestBodySize
        && request.ContentLength is { } contentLength
        && contentLength > maxRequestBodySize)
    {
        ProxyLog.RequestRejected(
            app.Logger,
            StatusCodes.Status413PayloadTooLarge,
            request.Method,
            request.Path,
            request.QueryString);
        await Utils.WriteErrorResponseAsync(
            context,
            StatusCodes.Status413PayloadTooLarge,
            "Payload Too Large");
        return;
    }

    try
    {
        // 创建上游请求消息并按原始路径编码转发请求体与请求头
        using var requestMessage = Utils.CreateProxyRequest(context, targetUri);
        var httpClient = context.RequestServices
            .GetRequiredService<IHttpClientFactory>()
            .CreateClient(upstreamClientName);

        // 组合客户端取消与上游超时令牌，使超时同时覆盖响应头等待和响应体下载阶段
        var upstreamTimeout = proxyOptions.UpstreamTimeout;
        using var upstreamTimeoutCts = upstreamTimeout is null
            ? null
            : CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        if (upstreamTimeoutCts is not null)
        {
            upstreamTimeoutCts.CancelAfter(upstreamTimeout!.Value);
        }

        var upstreamToken = upstreamTimeoutCts?.Token ?? context.RequestAborted;

        // 发送请求并流式读取上游响应，避免整包缓冲
        using var responseMessage = await httpClient.SendAsync(
            requestMessage,
            HttpCompletionOption.ResponseHeadersRead,
            upstreamToken);

        // 复制响应状态码和头部
        context.Response.StatusCode = (int)responseMessage.StatusCode;
        Utils.CopyResponseHeaders(responseMessage, context.Response);

        // 流式复制响应体，下载阶段同样受上游超时约束
        await using var responseStream = await responseMessage.Content.ReadAsStreamAsync(upstreamToken);
        await responseStream.CopyToAsync(context.Response.Body, upstreamToken);
        ProxyLog.RequestCompleted(
            app.Logger,
            request.Method,
            request.Path,
            request.QueryString,
            request.Protocol,
            targetUri,
            context.Response.StatusCode);
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
    {
        // 客户端取消请求
        ProxyLog.RequestCancelledByClient(app.Logger, request.Method, request.Path);
    }
    catch (OperationCanceledException ex)
    {
        // 上游超时或非客户端取消的取消异常按网关超时处理
        ProxyLog.RequestTimedOut(
            app.Logger,
            ex,
            request.Method,
            request.Path,
            request.QueryString,
            request.Protocol);
        await Utils.WriteErrorResponseAsync(context, StatusCodes.Status504GatewayTimeout, "Gateway Timeout");
    }
    catch (Exception ex)
    {
        // 流式读取请求体时 Kestrel 可能抛出请求体超限等客户端错误，应返回对应 4xx 而不是 502。
        if (Utils.GetBadHttpRequestStatusCode(ex) is int clientErrorStatusCode)
        {
            ProxyLog.RequestRejected(
                app.Logger,
                clientErrorStatusCode,
                request.Method,
                request.Path,
                request.QueryString);
            var errorMessage = clientErrorStatusCode == StatusCodes.Status413PayloadTooLarge
                ? "Payload Too Large"
                : "Bad Request";
            await Utils.WriteErrorResponseAsync(context, clientErrorStatusCode, errorMessage);
            return;
        }

        ProxyLog.RequestFailed(
            app.Logger,
            ex,
            request.Method,
            request.Path,
            request.QueryString,
            request.Protocol);
        await Utils.WriteErrorResponseAsync(context, StatusCodes.Status502BadGateway, "Bad Gateway");
    }
});
app.MapGet("/healthz", async context =>
{
    var request = context.Request;
    context.Response.StatusCode = StatusCodes.Status200OK;
    context.Response.ContentType = "text/plain; charset=utf-8";
    await context.Response.WriteAsync($"""
                                       {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} {request.Method} {request.Path}{request.QueryString} {request.Protocol}
                                       """);
});

app.Run();

public partial class Program;
