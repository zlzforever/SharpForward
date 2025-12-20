using System.Text.Json.Serialization;
using SharpForward;

var builder = WebApplication.CreateSlimBuilder(args);
// 配置Kestrel以提高性能
builder.WebHost.ConfigureKestrel(serverOptions =>
{
    serverOptions.AllowSynchronousIO = false; // 禁用同步IO
    serverOptions.Limits.MaxRequestBodySize = null; // 不限制请求体大小
}).UseUrls("http://*:9838");
builder.Services.AddHttpClient();
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, AppJsonSerializerContext.Default);
});
builder.Logging.AddConsole();
builder.Logging.SetMinimumLevel(LogLevel.Warning); // 生产环境减少日志
var app = builder.Build();
// 中间件：异常处理
app.UseExceptionHandler(exceptionHandlerApp =>
{
    exceptionHandlerApp.Run(async context =>
    {
        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        await context.Response.WriteAsync("Proxy error occurred");
    });
});

// 核心代理路由
app.Map("/invoke/{service}/method/{**path}", async context =>
{
    var service = context.Request.RouteValues["service"]?.ToString();
    if (string.IsNullOrEmpty(service))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        await context.Response.WriteAsync("""
                                          {
                                              "error": "ERR_DIRECT_INVOKE",
                                              "message": "failed getting service either from the URL path or the header sf-service"
                                          }
                                          """);
        return;
    }

    var path = context.Request.RouteValues["path"];
    var url = $"http://{service}/{path}{context.Request.QueryString}";
    // 创建HttpRequestMessage
    using var requestMessage = Utils.CreateProxyRequest(context, url);

    // 获取HttpClient（来自池）
    var httpClientFactory = context.RequestServices.GetRequiredService<IHttpClientFactory>();
    using var httpClient = httpClientFactory.CreateClient(service);

    try
    {
        // 发送请求并获取响应
        using var responseMessage = await httpClient.SendAsync(requestMessage,
            HttpCompletionOption.ResponseHeadersRead, // 流式接收响应
            context.RequestAborted);
        // 复制响应状态码和头部
        context.Response.StatusCode = (int)responseMessage.StatusCode;
        Utils.CopyResponseHeaders(responseMessage, context.Response);

        // 流式复制响应体
        await using var responseStream = await responseMessage.Content.ReadAsStreamAsync();
        await responseStream.CopyToAsync(context.Response.Body, 81920, context.RequestAborted);
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
    {
        // 客户端取消请求
        app.Logger.LogDebug("Request was cancelled by client");
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Proxy request failed");
        context.Response.StatusCode = StatusCodes.Status502BadGateway;
        await context.Response.WriteAsync("Bad Gateway");
    }
});
app.MapGet("/healthz", async context =>
{
    var request = context.Request;
    context.Response.StatusCode = StatusCodes.Status200OK;
    await context.Response.WriteAsync($"""
                                       {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} {request.Method} {request.Path}{request.QueryString} {request.Protocol}
                                       """);
});

app.Run();

[JsonSerializable(typeof(Empty))]
internal partial class AppJsonSerializerContext : JsonSerializerContext;