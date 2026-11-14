namespace SmlApp.Models;

/// <summary>
/// AI 判定的出厂默认值。
/// 仅在配置缺失时用作初始值；用户可在设置页随时替换为任意 OpenAI 兼容服务
/// （NVIDIA Build / NIM、自建网关、其他厂商），无需改代码。
///
/// 注意：这里只是默认占位配置，不是必须项。若该配置被提交到公开仓库，
/// 应在 NVIDIA 控制台吊销并重新生成。
/// </summary>
public static class AiDefaults
{
    public const string BaseUrl = "https://integrate.api.nvidia.com/v1";

    public const string ApiKey = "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";

    /// <summary>轻量分类任务用小参数模型即可，响应快、成本低。</summary>
    public const string Model = "meta/llama-3.1-8b-instruct";
}
