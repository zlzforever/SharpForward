namespace SharpForward;

public static class Utils
{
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
            "Proxy-Authorization"
        };

    // 跳过以下响应头部
    private static readonly HashSet<string> SkippedResponseHeaders =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "Transfer-Encoding",
            "Connection",
            "Keep-Alive",
            "Proxy-Authenticate",
            "Proxy-Authorization",
            "Server"
        };

    // 辅助方法：创建代理请求
    internal static HttpRequestMessage CreateProxyRequest(HttpContext context, string targetUrl)
    {
        var requestMessage = new HttpRequestMessage
        {
            RequestUri = new Uri(targetUrl),
            Method = new HttpMethod(context.Request.Method)
        };

        // 设置请求体
        if (context.Request.ContentLength is > 0)
        {
            requestMessage.Content = new StreamContent(context.Request.Body)
            {
                Headers =
                {
                    ContentLength = context.Request.ContentLength,
                    ContentType = context.Request.ContentType != null
                        ? new System.Net.Http.Headers.MediaTypeHeaderValue(context.Request.ContentType)
                        : null
                }
            };
        }

        // 复制请求头（排除特定头部）
        foreach (var header in context.Request.Headers)
        {
            var key = header.Key;

            // 跳过不应转发的头部
            if (ShouldSkipHeader(key))
            {
                continue;
            }

            if (!requestMessage.Headers.TryAddWithoutValidation(key, header.Value.ToArray()))
            {
                requestMessage.Content?.Headers.TryAddWithoutValidation(key, header.Value.ToArray());
            }
        }

        return requestMessage;
    }

    // 辅助方法：判断是否跳过头部
    private static bool ShouldSkipHeader(string headerName)
    {
        return SkippedRequestHeaders.Contains(headerName);
    }

    // 辅助方法：复制响应头部
    internal static void CopyResponseHeaders(HttpResponseMessage responseMessage, HttpResponse response)
    {
        foreach (var header in responseMessage.Headers)
        {
            if (SkippedResponseHeaders.Contains(header.Key))
            {
                continue;
            }

            response.Headers[header.Key] = header.Value.ToArray();
        }

        foreach (var header in responseMessage.Content.Headers)
        {
            if (SkippedResponseHeaders.Contains(header.Key))
            {
                continue;
            }

            response.Headers[header.Key] = header.Value.ToArray();
        }
    }
}