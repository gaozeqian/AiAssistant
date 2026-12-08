using System.Net;
using System.Net.Sockets;

namespace AiAssistant.Models;

/// <summary>
/// Chinese, actionable messages for model endpoint failures. These strings surface directly in the
/// desktop, CLI and benchmark reports, so they must never contain response bodies, prompts or keys.
/// </summary>
public static class ModelErrorMessages
{
    public static string ForStatus(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
            "鉴权失败：接口密钥无效或权限不足，请检查密钥后重试。",
        HttpStatusCode.NotFound =>
            "端点或模型不存在：请检查接口地址（OpenAI 兼容服务通常以 /v1 结尾）与模型名。",
        HttpStatusCode.RequestTimeout =>
            "模型请求超时：端点响应过慢，请检查网络或调大请求超时。",
        HttpStatusCode.TooManyRequests =>
            "模型服务限流：请稍后重试，或降低请求频率与并发。",
        _ when (int)status >= 500 =>
            $"模型服务异常（HTTP {(int)status}）：请检查端点日志后重试。",
        _ => $"模型端点返回 HTTP {(int)status}：请检查地址、模型名与密钥。"
    };

    public static string ForException(Exception exception) => exception switch
    {
        ModelGatewayException => exception.Message,
        OperationCanceledException =>
            "模型请求超时：端点未在时限内响应，请检查网络或调大请求超时。",
        HttpRequestException { InnerException: SocketException } =>
            "无法连接模型端点：请确认服务已启动、地址与端口正确，并检查防火墙或代理。",
        HttpRequestException =>
            "模型请求失败：无法连接端点，请检查网络、TLS/代理或企业 CA 配置。",
        _ => $"模型请求失败（{exception.GetType().Name}）：请检查端点与模型配置。"
    };
}
