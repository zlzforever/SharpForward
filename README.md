# SharpForward

SharpForward is a lightweight, high-performance HTTP proxy built with .NET Core, designed for seamless request forwarding with optimal performance and minimal resource usage.

## Configuration

| Setting | Default | Description |
|---------|---------|-------------|
| `Proxy:MaxRequestBodySizeBytes` | `104857600` (100 MiB) | Maximum accepted request body size in bytes. Use `-1` for unlimited. |
| `Proxy:UpstreamTimeoutSeconds` | `100` | Total timeout in seconds for sending the upstream request and downloading the response body. Use `0` to disable. |

Settings can be changed in `appsettings.json` or overridden with environment variables:

```bash
Proxy__MaxRequestBodySizeBytes=209715200
Proxy__UpstreamTimeoutSeconds=300
```
