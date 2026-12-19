using System.Diagnostics.CodeAnalysis;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;

namespace SharpForward;

/// <summary>
/// 提供 HTTP 反向代理所需的 URI 构建、请求体转发、逐跳头过滤和响应头复制等辅助能力。
/// 适用于 SharpForward 将外部请求透明转发到 HTTP 上游服务的场景，依赖 ASP.NET Core 的 HttpContext 与 HttpClient 消息模型。
/// </summary>
public static class Utils
{
    // 请求方向需要剥离的逐跳头以及由代理单独处理的 Content-Length。
    private static readonly HashSet<string> SkippedRequestHeaders =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "Host",
            "Connection",
            "Upgrade",
            "Transfer-Encoding",
            "Keep-Alive",
            "Proxy-Connection",
            "Proxy-Authenticate",
            "Proxy-Authorization",
            "TE",
            "Trailer",
            "Content-Length"
        };

    // 响应方向需要剥离的逐跳头以及由 Kestrel 自行生成的 Server 头。
    private static readonly HashSet<string> SkippedResponseHeaders =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "Transfer-Encoding",
            "Connection",
            "Keep-Alive",
            "Proxy-Authenticate",
            "Proxy-Authorization",
            "Proxy-Connection",
            "TE",
            "Trailer",
            "Upgrade",
            "Server"
        };

    /// <summary>
    /// 校验上游服务主机格式，并根据当前请求的原始 request-target 构建上游绝对 URI。
    /// 路径和查询字符串保持客户端发送时的原始编码，避免被路由解码或 Uri 规范化改写。
    /// </summary>
    /// <param name="service">路由传入的上游服务主机，格式必须为 host 或 host:port，不能为空且不能包含路径、userinfo、空白或控制字符；可为 null。</param>
    /// <param name="context">当前代理请求上下文，不能为 null，用于读取原始 request-target 与路径信息。</param>
    /// <param name="targetUri">构建成功时返回保留原始路径编码和查询字符串的上游 URI；失败时为 null。</param>
    /// <returns>service 与路径均合法且 URI 创建成功时返回 true，否则返回 false。</returns>
    /// <exception cref="ArgumentNullException">当 <paramref name="context"/> 为 null 时抛出。</exception>
    internal static bool TryCreateUpstreamUri(
        string? service,
        HttpContext context,
        [NotNullWhen(true)] out Uri? targetUri)
    {
        ArgumentNullException.ThrowIfNull(context);
        targetUri = null;

        if (!IsValidServiceHost(service))
        {
            return false;
        }

        // 优先读取原始 request-target 以保留 %2F、%3F、%23 等百分号编码；缺失时回退到 Path + QueryString。
        var rawTarget = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
        if (string.IsNullOrEmpty(rawTarget) || rawTarget[0] != '/')
        {
            rawTarget = (context.Request.Path.Value ?? "/") + context.Request.QueryString.Value;
        }

        var queryIndex = rawTarget.IndexOf('?');
        var rawPath = queryIndex >= 0 ? rawTarget[..queryIndex] : rawTarget;
        var rawQuery = queryIndex >= 0 ? rawTarget[queryIndex..] : string.Empty;

        // 当前路由固定为 /s1/{service}/p/{**path}，按原始斜杠定位 /p 之后的路径后缀。
        var firstSlash = rawPath.IndexOf('/', 1);
        var secondSlash = firstSlash >= 0 ? rawPath.IndexOf('/', firstSlash + 1) : -1;
        if (secondSlash < 0)
        {
            return false;
        }

        var thirdSlash = rawPath.IndexOf('/', secondSlash + 1);
        var rawSuffix = thirdSlash >= 0 ? rawPath[thirdSlash..] : "/";
        if (rawSuffix.Length == 0)
        {
            rawSuffix = "/";
        }

        var targetUrl = $"http://{service}{rawSuffix}{rawQuery}";
        // 禁用路径与查询规范化，防止 %2e%2e 等编码段或双斜杠被本地 Uri 改写。
        if (!Uri.TryCreate(
                targetUrl,
                new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true },
                out var createdUri))
        {
            return false;
        }

        targetUri = createdUri;
        return true;
    }

    /// <summary>
    /// 根据当前 HttpContext 创建转发到上游的 HttpRequestMessage，复制请求方法、请求体和端到端请求头。
    /// 支持 Content-Length、Transfer-Encoding chunked 以及 HTTP/2 无 Content-Length 的请求体转发。
    /// </summary>
    /// <param name="context">当前代理请求上下文，不能为 null；请求体流会被包装为 StreamContent 并在消息释放时释放。</param>
    /// <param name="targetUri">已经过校验并保留原始路径编码的上游绝对 URI，不能为 null。</param>
    /// <returns>可直接发送给 HttpClient 的 HttpRequestMessage 实例，调用方负责释放。</returns>
    /// <exception cref="ArgumentNullException">当 <paramref name="context"/> 或 <paramref name="targetUri"/> 为 null 时抛出。</exception>
    internal static HttpRequestMessage CreateProxyRequest(HttpContext context, Uri targetUri)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(targetUri);

        var request = context.Request;
        var requestMessage = new HttpRequestMessage
        {
            RequestUri = targetUri,
            Method = GetHttpMethod(request.Method)
        };

        // 使用请求体检测特性判断是否存在 body，避免 chunked 或 HTTP/2 请求因 ContentLength 为 null 而丢失请求体。
        if (HasRequestBody(context))
        {
            var content = new StreamContent(request.Body);
            // 仅在已知正数长度时设置 Content-Length，未知长度交由 HttpClient 自动使用 chunked/HTTP2 分帧。
            if (request.ContentLength is > 0)
            {
                content.Headers.ContentLength = request.ContentLength;
            }

            requestMessage.Content = content;
        }

        // 解析 Connection 头声明的逐跳扩展头，复制其他请求头时必须一并剥离。
        var connectionTokens = ParseConnectionHeader(request.Headers["Connection"]);
        foreach (var header in request.Headers)
        {
            var key = header.Key;
            if (SkippedRequestHeaders.Contains(key) || connectionTokens?.Contains(key) == true)
            {
                continue;
            }

            // 先尝试放入请求头集合；Content-Type 等内容头会自动回退到 Content.Headers，避免重复写入与格式解析异常。
            if (!TryAddHeaderWithoutValidation(requestMessage.Headers, key, header.Value))
            {
                if (requestMessage.Content is not null)
                {
                    TryAddHeaderWithoutValidation(requestMessage.Content.Headers, key, header.Value);
                }
            }
        }

        return requestMessage;
    }

    /// <summary>
    /// 将上游响应头复制到当前 HttpResponse，自动跳过逐跳头、Connection 声明的扩展头以及 Server 头。
    /// </summary>
    /// <param name="responseMessage">上游服务返回的 HttpResponseMessage，不能为 null。</param>
    /// <param name="response">当前代理请求对应的 HttpResponse，不能为 null。</param>
    /// <exception cref="ArgumentNullException">当 <paramref name="responseMessage"/> 或 <paramref name="response"/> 为 null 时抛出。</exception>
    internal static void CopyResponseHeaders(HttpResponseMessage responseMessage, HttpResponse response)
    {
        ArgumentNullException.ThrowIfNull(responseMessage);
        ArgumentNullException.ThrowIfNull(response);

        HashSet<string>? connectionTokens = null;
        if (responseMessage.Headers.TryGetValues("Connection", out var connectionValues))
        {
            connectionTokens = ParseConnectionHeader(connectionValues);
        }

        // 先复制普通响应头，再复制内容相关响应头，两者都遵循相同的逐跳头过滤规则。
        foreach (var header in responseMessage.Headers)
        {
            if (ShouldSkipResponseHeader(header.Key, connectionTokens))
            {
                continue;
            }

            SetResponseHeader(response, header.Key, header.Value);
        }

        foreach (var header in responseMessage.Content.Headers)
        {
            if (ShouldSkipResponseHeader(header.Key, connectionTokens))
            {
                continue;
            }

            SetResponseHeader(response, header.Key, header.Value);
        }
    }

    /// <summary>
    /// 从异常链中识别请求体超限等由 Kestrel 抛出的客户端错误，并返回对应 HTTP 状态码。
    /// </summary>
    /// <param name="exception">需要检查的异常对象，不能为 null。</param>
    /// <returns>异常链中存在 BadHttpRequestException 时返回其 StatusCode，否则返回 null。</returns>
    internal static int? GetBadHttpRequestStatusCode(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is Microsoft.AspNetCore.Http.BadHttpRequestException httpBadRequestException)
            {
                return httpBadRequestException.StatusCode;
            }
        }

        return null;
    }

    /// <summary>
    /// 向客户端写入纯文本错误响应；若响应已经开始则直接中止连接，避免修改已发送的响应状态和响应头。
    /// </summary>
    /// <param name="context">当前请求上下文，不能为 null。</param>
    /// <param name="statusCode">要返回的 HTTP 状态码，应为 4xx 或 5xx 错误码。</param>
    /// <param name="message">返回给客户端的纯文本错误信息，不能为 null。</param>
    /// <returns>表示错误响应写入过程的异步任务。</returns>
    /// <exception cref="ArgumentNullException">当 <paramref name="context"/> 或 <paramref name="message"/> 为 null 时抛出。</exception>
    internal static async Task WriteErrorResponseAsync(HttpContext context, int statusCode, string message)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(message);

        // 响应已开始后无法再改状态码和响应头，直接中断连接让客户端感知响应不完整。
        if (context.Response.HasStarted)
        {
            context.Abort();
            return;
        }

        context.Response.Clear();
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "text/plain; charset=utf-8";
        await context.Response.WriteAsync(message, context.RequestAborted);
    }

    /// <summary>
    /// 校验 service 主机字符串是否为合法的 host 或 host:port，并排除可能改变 URL 目标主机的字符。
    /// </summary>
    /// <param name="service">待校验的服务主机字符串，可为 null。</param>
    /// <returns>格式合法且可被 Uri 解析为纯主机地址时返回 true，否则返回 false。</returns>
    private static bool IsValidServiceHost(string? service)
    {
        if (string.IsNullOrWhiteSpace(service))
        {
            return false;
        }

        // 拒绝 userinfo、路径、query、fragment、空白和控制字符，防止 URL 拼接改变请求目标主机。
        foreach (var ch in service)
        {
            if (ch is '/' or '\\' or '?' or '#' or '@' || char.IsWhiteSpace(ch) || char.IsControl(ch))
            {
                return false;
            }
        }

        if (!Uri.TryCreate($"http://{service}/", UriKind.Absolute, out var serviceUri))
        {
            return false;
        }

        return string.Equals(serviceUri.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal)
            && !string.IsNullOrEmpty(serviceUri.Host)
            && serviceUri.UserInfo.Length == 0
            && serviceUri.AbsolutePath == "/"
            && serviceUri.Query.Length == 0
            && serviceUri.Fragment.Length == 0;
    }

    /// <summary>
    /// 判断当前请求是否可能存在请求体，兼容已知 Content-Length、chunked 和 HTTP/2 无 Content-Length 场景。
    /// </summary>
    /// <param name="context">当前请求上下文，不能为 null。</param>
    /// <returns>请求可能携带请求体时返回 true，否则返回 false。</returns>
    private static bool HasRequestBody(HttpContext context)
    {
        var request = context.Request;
        if (request.ContentLength is > 0)
        {
            return true;
        }

        if (request.ContentLength is not null)
        {
            return false;
        }

        if (context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true)
        {
            return true;
        }

        // 非 Kestrel 宿主或测试环境缺少该特性时，以 Transfer-Encoding 头作为兜底判断。
        return request.Headers.ContainsKey("Transfer-Encoding");
    }

    /// <summary>
    /// 将 StringValues 形式的请求头写入目标头集合，单值时直接使用字符串重载以避免数组分配。
    /// </summary>
    /// <param name="headers">目标 HttpHeaders 集合，不能为 null。</param>
    /// <param name="headerName">要写入的头名称，不能为空。</param>
    /// <param name="values">原始请求头值，不能为空集合。</param>
    /// <returns>头被目标集合接受时返回 true，否则返回 false（例如内容头写入请求头集合）。</returns>
    private static bool TryAddHeaderWithoutValidation(HttpHeaders headers, string headerName, StringValues values)
    {
        if (values.Count == 1)
        {
            return headers.TryAddWithoutValidation(headerName, values[0]);
        }

        return headers.TryAddWithoutValidation(headerName, values.ToArray());
    }

    /// <summary>
    /// 获取请求方法对应的 HttpMethod 实例，常见标准方法复用静态缓存以减少每请求对象分配。
    /// </summary>
    /// <param name="method">来自当前请求的 HTTP 方法字符串，不能为空。</param>
    /// <returns>标准方法对应的静态实例，非标准方法返回新建的 HttpMethod 实例。</returns>
    private static HttpMethod GetHttpMethod(string method)
    {
        return method switch
        {
            "GET" => HttpMethod.Get,
            "POST" => HttpMethod.Post,
            "PUT" => HttpMethod.Put,
            "DELETE" => HttpMethod.Delete,
            "HEAD" => HttpMethod.Head,
            "OPTIONS" => HttpMethod.Options,
            "TRACE" => HttpMethod.Trace,
            "PATCH" => HttpMethod.Patch,
            _ => new HttpMethod(method)
        };
    }

    /// <summary>
    /// 解析 Connection 头中以逗号分隔的逐跳扩展头名称，便于在转发时一并剥离。
    /// </summary>
    /// <param name="headerValues">Connection 头的所有原始值，可为 null 或空集合。</param>
    /// <returns>包含所有非空头名称且忽略大小写的集合；没有有效名称时返回 null。</returns>
    private static HashSet<string>? ParseConnectionHeader(IEnumerable<string?>? headerValues)
    {
        if (headerValues is null)
        {
            return null;
        }

        HashSet<string>? tokens = null;
        foreach (var value in headerValues)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            foreach (var segment in value.Split(','))
            {
                var token = segment.Trim();
                if (token.Length == 0)
                {
                    continue;
                }

                tokens ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                tokens.Add(token);
            }
        }

        return tokens;
    }

    /// <summary>
    /// 判断响应头是否属于应剥离的逐跳头或 Connection 头声明的扩展头。
    /// </summary>
    /// <param name="headerName">待判断的响应头名称，不能为空。</param>
    /// <param name="connectionTokens">Connection 头解析出的扩展头集合，可为 null。</param>
    /// <returns>需要跳过该响应头时返回 true，否则返回 false。</returns>
    private static bool ShouldSkipResponseHeader(string headerName, HashSet<string>? connectionTokens)
    {
        return SkippedResponseHeaders.Contains(headerName)
            || connectionTokens?.Contains(headerName) == true;
    }

    /// <summary>
    /// 将上游响应头值写入当前响应，尽量复用已存在的数组以减少重复分配。
    /// </summary>
    /// <param name="response">当前代理请求对应的 HttpResponse，不能为 null。</param>
    /// <param name="headerName">要写入的响应头名称，不能为空。</param>
    /// <param name="values">上游响应头值集合，不能为 null。</param>
    private static void SetResponseHeader(HttpResponse response, string headerName, IEnumerable<string> values)
    {
        var headerValues = values as string[] ?? values.ToArray();
        response.Headers[headerName] = new StringValues(headerValues);
    }
}
