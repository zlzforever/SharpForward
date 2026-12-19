using Microsoft.Extensions.Logging;

namespace SharpForward;

/// <summary>
/// 集中定义代理热路径使用的源生成日志方法，减少运行期日志格式化产生的装箱与字符串分配。
/// 适用于代理请求完成、非法目标、客户端取消以及上游超时或异常等日志输出场景。
/// </summary>
internal static partial class ProxyLog
{
    /// <summary>
    /// 记录代理请求完成后的方法、路径、上游地址和响应状态码。
    /// </summary>
    /// <param name="logger">目标日志记录器，不能为 null。</param>
    /// <param name="method">客户端请求方法，不能为 null。</param>
    /// <param name="path">客户端请求路径。</param>
    /// <param name="queryString">客户端请求查询字符串。</param>
    /// <param name="protocol">客户端请求协议版本，不能为 null。</param>
    /// <param name="upstream">实际转发到的上游 URI，不能为 null。</param>
    /// <param name="statusCode">返回给客户端的 HTTP 状态码。</param>
    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "{Method} {Path}{QueryString} {Protocol} -> {Upstream} {StatusCode}")]
    internal static partial void RequestCompleted(
        ILogger logger,
        string method,
        PathString path,
        QueryString queryString,
        string protocol,
        Uri upstream,
        int statusCode);

    /// <summary>
    /// 记录无法解析或校验失败的代理目标请求。
    /// </summary>
    /// <param name="logger">目标日志记录器，不能为 null。</param>
    /// <param name="method">客户端请求方法，不能为 null。</param>
    /// <param name="path">客户端请求路径。</param>
    /// <param name="queryString">客户端请求查询字符串。</param>
    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Invalid proxy target: {Method} {Path}{QueryString}")]
    internal static partial void InvalidProxyTarget(
        ILogger logger,
        string method,
        PathString path,
        QueryString queryString);

    /// <summary>
    /// 记录客户端主动取消代理请求的调试信息。
    /// </summary>
    /// <param name="logger">目标日志记录器，不能为 null。</param>
    /// <param name="method">客户端请求方法，不能为 null。</param>
    /// <param name="path">客户端请求路径。</param>
    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Request was cancelled by client: {Method} {Path}")]
    internal static partial void RequestCancelledByClient(
        ILogger logger,
        string method,
        PathString path);

    /// <summary>
    /// 记录上游请求超时异常。
    /// </summary>
    /// <param name="logger">目标日志记录器，不能为 null。</param>
    /// <param name="exception">捕获到的超时取消异常，不能为 null。</param>
    /// <param name="method">客户端请求方法，不能为 null。</param>
    /// <param name="path">客户端请求路径。</param>
    /// <param name="queryString">客户端请求查询字符串。</param>
    /// <param name="protocol">客户端请求协议版本，不能为 null。</param>
    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Proxy request timed out: {Method} {Path}{QueryString} {Protocol}")]
    internal static partial void RequestTimedOut(
        ILogger logger,
        Exception exception,
        string method,
        PathString path,
        QueryString queryString,
        string protocol);

    /// <summary>
    /// 记录因请求体过大或其他客户端请求错误被拒绝的请求。
    /// </summary>
    /// <param name="logger">目标日志记录器，不能为 null。</param>
    /// <param name="statusCode">返回给客户端的 HTTP 错误状态码。</param>
    /// <param name="method">客户端请求方法，不能为 null。</param>
    /// <param name="path">客户端请求路径。</param>
    /// <param name="queryString">客户端请求查询字符串。</param>
    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Request rejected with status {StatusCode}: {Method} {Path}{QueryString}")]
    internal static partial void RequestRejected(
        ILogger logger,
        int statusCode,
        string method,
        PathString path,
        QueryString queryString);

    /// <summary>
    /// 记录代理转发失败的异常信息。
    /// </summary>
    /// <param name="logger">目标日志记录器，不能为 null。</param>
    /// <param name="exception">捕获到的转发异常，不能为 null。</param>
    /// <param name="method">客户端请求方法，不能为 null。</param>
    /// <param name="path">客户端请求路径。</param>
    /// <param name="queryString">客户端请求查询字符串。</param>
    /// <param name="protocol">客户端请求协议版本，不能为 null。</param>
    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Proxy request failed: {Method} {Path}{QueryString} {Protocol}")]
    internal static partial void RequestFailed(
        ILogger logger,
        Exception exception,
        string method,
        PathString path,
        QueryString queryString,
        string protocol);
}
