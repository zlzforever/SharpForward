using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace SharpForward;

/// <summary>
/// 保存代理运行期可配置参数，并负责从应用配置中解析和校验这些参数。
/// 适用于启动阶段读取 Proxy 配置节，控制 Kestrel 请求体上限以及上游请求和下载超时。
/// </summary>
internal sealed class ProxyOptions
{
    /// <summary>配置键：允许的最大请求体字节数。</summary>
    internal const string MaxRequestBodySizeKey = "Proxy:MaxRequestBodySizeBytes";

    /// <summary>配置键：上游请求与响应下载超时秒数。</summary>
    internal const string UpstreamTimeoutKey = "Proxy:UpstreamTimeoutSeconds";

    /// <summary>默认最大请求体大小：100 MiB，兼顾常规文件上传与内存/带宽保护。</summary>
    internal const long DefaultMaxRequestBodySizeBytes = 100L * 1024 * 1024;

    /// <summary>默认上游请求与响应下载超时：100 秒，与原 HttpClient 默认超时保持一致。</summary>
    internal static readonly TimeSpan DefaultUpstreamTimeout = TimeSpan.FromSeconds(100);

    /// <summary>
    /// 获取允许的最大请求体字节数；为 null 表示不限制请求体大小。
    /// </summary>
    internal long? MaxRequestBodySizeBytes { get; init; } = DefaultMaxRequestBodySizeBytes;

    /// <summary>
    /// 获取上游请求发送和响应体下载的总超时时间；为 null 表示不启用超时限制。
    /// </summary>
    internal TimeSpan? UpstreamTimeout { get; init; } = DefaultUpstreamTimeout;

    /// <summary>
    /// 从应用配置加载代理参数；缺失配置项使用默认值，非法配置值抛出异常以便启动时快速失败。
    /// </summary>
    /// <param name="configuration">应用配置对象，不能为 null；键使用 Proxy:MaxRequestBodySizeBytes 和 Proxy:UpstreamTimeoutSeconds。</param>
    /// <returns>已完成校验的代理配置实例。</returns>
    /// <exception cref="ArgumentNullException">当 <paramref name="configuration"/> 为 null 时抛出。</exception>
    /// <exception cref="InvalidOperationException">当配置值不是有效整数、超出允许范围或超出 TimeSpan 可表示范围时抛出。</exception>
    internal static ProxyOptions Load(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        return new ProxyOptions
        {
            MaxRequestBodySizeBytes = ParseMaxRequestBodySize(configuration[MaxRequestBodySizeKey]),
            UpstreamTimeout = ParseUpstreamTimeout(configuration[UpstreamTimeoutKey])
        };
    }

    /// <summary>
    /// 解析最大请求体大小配置，支持 -1 表示不限制请求体大小。
    /// </summary>
    /// <param name="rawValue">配置原始字符串；为 null 时使用默认值。</param>
    /// <returns>最大请求体字节数；null 表示不限制。</returns>
    /// <exception cref="InvalidOperationException">当配置值不是整数、为 0 或小于 -1 时抛出。</exception>
    private static long? ParseMaxRequestBodySize(string? rawValue)
    {
        if (rawValue is null)
        {
            return DefaultMaxRequestBodySizeBytes;
        }

        if (!long.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
        {
            throw new InvalidOperationException(
                $"{MaxRequestBodySizeKey} 配置值 '{rawValue}' 不是有效的整数。");
        }

        // -1 表示取消请求体大小限制，与 Kestrel MaxRequestBodySize = null 语义对应。
        if (value == -1)
        {
            return null;
        }

        if (value <= 0)
        {
            throw new InvalidOperationException(
                $"{MaxRequestBodySizeKey} 必须为 -1（不限制）或大于 0 的字节数，当前值：{value}。");
        }

        return value;
    }

    /// <summary>
    /// 解析上游请求与下载超时配置，支持 0 表示禁用超时。
    /// </summary>
    /// <param name="rawValue">配置原始字符串；为 null 时使用默认值。</param>
    /// <returns>上游超时时间；null 表示禁用超时。</returns>
    /// <exception cref="InvalidOperationException">当配置值不是整数、为负数或超出 TimeSpan 可表示范围时抛出。</exception>
    private static TimeSpan? ParseUpstreamTimeout(string? rawValue)
    {
        if (rawValue is null)
        {
            return DefaultUpstreamTimeout;
        }

        if (!long.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds))
        {
            throw new InvalidOperationException(
                $"{UpstreamTimeoutKey} 配置值 '{rawValue}' 不是有效的整数秒数。");
        }

        if (seconds < 0)
        {
            throw new InvalidOperationException(
                $"{UpstreamTimeoutKey} 必须为 0（不限制）或大于 0 的秒数，当前值：{seconds}。");
        }

        if (seconds == 0)
        {
            return null;
        }

        if (seconds > (long)TimeSpan.MaxValue.TotalSeconds)
        {
            throw new InvalidOperationException(
                $"{UpstreamTimeoutKey} 超出 TimeSpan 可表示的时间范围，当前值：{seconds}。");
        }

        return TimeSpan.FromSeconds(seconds);
    }
}
