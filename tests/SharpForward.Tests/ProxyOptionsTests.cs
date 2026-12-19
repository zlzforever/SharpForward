using Microsoft.Extensions.Configuration;
using Xunit;

namespace SharpForward.Tests;

/// <summary>
/// 验证代理配置项的默认值、覆盖值、无限制哨兵值和非法值校验。
/// 适用于确保 MaxRequestBodySize 与上游超时配置在启动阶段按预期解析。
/// </summary>
public sealed class ProxyOptionsTests
{
    /// <summary>
    /// 验证未配置时使用 100 MiB 请求体上限和 100 秒上游超时。
    /// </summary>
    [Fact]
    public void Load_UsesDefaultsWhenSettingsMissing()
    {
        var configuration = new ConfigurationBuilder().Build();

        var options = ProxyOptions.Load(configuration);

        Assert.Equal(104_857_600, options.MaxRequestBodySizeBytes);
        Assert.Equal(TimeSpan.FromSeconds(100), options.UpstreamTimeout);
    }

    /// <summary>
    /// 验证配置中的请求体字节数和上游超时秒数会被正确解析。
    /// </summary>
    [Fact]
    public void Load_ReadsConfiguredValues()
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            [ProxyOptions.MaxRequestBodySizeKey] = "1048576",
            [ProxyOptions.UpstreamTimeoutKey] = "30"
        });

        var options = ProxyOptions.Load(configuration);

        Assert.Equal(1_048_576, options.MaxRequestBodySizeBytes);
        Assert.Equal(TimeSpan.FromSeconds(30), options.UpstreamTimeout);
    }

    /// <summary>
    /// 验证 -1 请求体上限和 0 超时秒数会映射为不限制。
    /// </summary>
    [Fact]
    public void Load_MapsSentinelsToUnlimited()
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            [ProxyOptions.MaxRequestBodySizeKey] = "-1",
            [ProxyOptions.UpstreamTimeoutKey] = "0"
        });

        var options = ProxyOptions.Load(configuration);

        Assert.Null(options.MaxRequestBodySizeBytes);
        Assert.Null(options.UpstreamTimeout);
    }

    /// <summary>
    /// 验证非法请求体上限配置会抛出明确异常并阻止错误配置被静默接受。
    /// </summary>
    /// <param name="rawValue">非法的请求体上限配置字符串。</param>
    [Theory]
    [InlineData("0")]
    [InlineData("-2")]
    [InlineData("abc")]
    public void Load_RejectsInvalidMaxRequestBodySize(string rawValue)
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            [ProxyOptions.MaxRequestBodySizeKey] = rawValue
        });

        Assert.Throws<InvalidOperationException>(() => ProxyOptions.Load(configuration));
    }

    /// <summary>
    /// 验证负数、非数字和超出 TimeSpan 范围的上游超时配置会被拒绝。
    /// </summary>
    /// <param name="rawValue">非法的上游超时秒数配置字符串。</param>
    [Theory]
    [InlineData("-1")]
    [InlineData("abc")]
    [InlineData("9223372036854775807")]
    public void Load_RejectsInvalidUpstreamTimeout(string rawValue)
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            [ProxyOptions.UpstreamTimeoutKey] = rawValue
        });

        Assert.Throws<InvalidOperationException>(() => ProxyOptions.Load(configuration));
    }

    /// <summary>
    /// 使用内存配置源构建测试配置。
    /// </summary>
    /// <param name="values">需要加入配置的键值集合。</param>
    /// <returns>包含指定配置项的应用配置。</returns>
    private static IConfiguration BuildConfiguration(Dictionary<string, string?> values)
    {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();
    }
}
