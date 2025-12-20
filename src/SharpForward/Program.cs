using System.Text.Json.Serialization;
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
app.Map("/s1/{service}/p/{**path}", async context =>
{
    var request = context.Request;
    var service = request.RouteValues["service"]?.ToString();
    if (string.IsNullOrEmpty(service))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        await context.Response.WriteAsync("""
                                          {
                                              "error": "ERR_DIRECT_INVOKE",
                                              "message": "failed getting service either from the URL path"
                                          }
                                          """);
        app.Logger.LogError(
            "failed getting service either from the URL path: {Method} {Path}{QueryString} {Protocol}",
            request.Method, request.Path, request.QueryString, request.Protocol);
        return;
    }

    var path = request.RouteValues["path"];
    var upstream = $"{service}/{path}{request.QueryString}";
    var url = $"http://{upstream}";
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
        app.Logger.LogInformation(
            "{Method} {Path}{QueryString} {Protocol} -> {Upstream} {StatusCode}",
            request.Method, request.Path, request.QueryString, request.Protocol, upstream, context.Response.StatusCode);
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
    {
        // 客户端取消请求
        app.Logger.LogDebug("Request was cancelled by client");
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex,
            "Proxy request failed: {Method} {Path}{QueryString} {Protocol}",
            request.Method, request.Path, request.QueryString, request.Protocol);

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