using System.Net;
using System.Text.Json;

namespace Rasengan.Core.Mistral;

/// <summary>
/// Represents a Mistral API billing / subscription allowance error (HTTP 402 or quota codes 2300..2314).
/// </summary>
public sealed class MistralBillingException : Exception
{
    public HttpStatusCode StatusCode { get; }
    public string? ErrorCode { get; }
    public string RawMessage { get; }
    public string UserFriendlyMessage { get; }

    public MistralBillingException(
        HttpStatusCode statusCode,
        string? errorCode,
        string rawMessage,
        string userFriendlyMessage)
        : base(userFriendlyMessage)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
        RawMessage = rawMessage;
        UserFriendlyMessage = userFriendlyMessage;
    }

    public static bool TryParse(HttpStatusCode statusCode, string responseBody, out MistralBillingException? exception)
    {
        exception = null;
        string? code = null;
        string rawMsg = responseBody;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(responseBody);
            JsonElement root = doc.RootElement;
            if (root.TryGetProperty("code", out JsonElement codeEl))
            {
                code = codeEl.ValueKind == JsonValueKind.String
                    ? codeEl.GetString()
                    : codeEl.ToString();
            }

            if (root.TryGetProperty("message", out JsonElement msgEl) && msgEl.ValueKind == JsonValueKind.String)
            {
                rawMsg = msgEl.GetString() ?? responseBody;
            }
        }
        catch
        {
        }

        bool isBillingCode = code is "2300" or "2303" or "2304" or "2308" or "2309" or "2310" or "2311" or "2312" or "2313" or "2314";
        if (statusCode != HttpStatusCode.PaymentRequired && !isBillingCode)
        {
            return false;
        }

        string friendly = code switch
        {
            "2303" => "Your included Mistral subscription API allowance is 100% used (code 2303). Rasengan stopped cleanly with €0 Pay-As-You-Go overage.",
            "2304" => "Your Mistral Vibe allowance is exhausted (code 2304).",
            "2314" => "Your Mistral account is on Free mode, which has no included API allowance (code 2314). Upgrade to Mistral Pro/Max/Team or enable an API allowance in admin.mistral.ai/subscription.",
            "2300" => "Your Mistral monthly overage spending cap was reached (code 2300). Rasengan stopped cleanly.",
            "2308" => "Your Mistral prepaid credit balance is empty (code 2308).",
            "2309" or "2310" or "2311" or "2312" or "2313" => $"A Mistral workspace/key spending limit was reached (code {code}). Rasengan stopped cleanly.",
            _ => $"Mistral subscription/billing limit reached (HTTP 402): {rawMsg}"
        };

        exception = new MistralBillingException(statusCode, code, rawMsg, friendly);
        return true;
    }
}

public sealed class MistralApiException : HttpRequestException
{
    public string? ErrorCode { get; }
    public string? ErrorType { get; }
    public string RawBody { get; }

    public bool IsRecoverableHistoryError =>
        ErrorCode is "3230" or "3210" or "3240" ||
        string.Equals(ErrorType, "invalid_request_message_order", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(ErrorType, "invalid_request_assistant_message", StringComparison.OrdinalIgnoreCase) ||
        RawBody.Contains("Not the same number of function calls", StringComparison.OrdinalIgnoreCase) ||
        RawBody.Contains("Assistant message must have either content or tool_calls", StringComparison.OrdinalIgnoreCase) ||
        RawBody.Contains("context_length", StringComparison.OrdinalIgnoreCase);

    public MistralApiException(
        HttpStatusCode statusCode,
        string? errorCode,
        string? errorType,
        string rawBody,
        string message)
        : base(message, null, statusCode)
    {
        ErrorCode = errorCode;
        ErrorType = errorType;
        RawBody = rawBody;
    }

    public static MistralApiException FromResponse(HttpStatusCode statusCode, string? reasonPhrase, string body)
    {
        string? code = null;
        string? type = null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("code", out JsonElement cEl))
            {
                code = cEl.ValueKind == JsonValueKind.String ? cEl.GetString() : cEl.ToString();
            }

            if (doc.RootElement.TryGetProperty("type", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.String)
            {
                type = tEl.GetString();
            }
        }
        catch
        {
        }

        string truncated = body.Length <= 400 ? body : string.Concat(body.AsSpan(0, 400), "…");
        return new MistralApiException(
            statusCode,
            code,
            type,
            body,
            $"Mistral API returned {(int)statusCode} ({reasonPhrase}): {truncated}");
    }
}
