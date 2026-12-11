using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentManager.Core.Accounts;

/// <summary>A token to read one account's usage with, or why there is none. Never logged or shown.</summary>
public sealed record UsageToken(string? AccessToken, string? AccountId, string? Problem)
{
    public static UsageToken Missing(string problem)
    {
        return new UsageToken(null, null, problem);
    }
}

/// <summary>What a token endpoint gave back for a refresh; <see cref="RefreshToken"/> is null when it kept the old one.</summary>
public sealed record TokenGrant(string? AccessToken, string? RefreshToken, long ExpiresInSeconds, long? RefreshExpiresInSeconds, string? Scope, string? Problem);

/// <summary>A usage call's answer: its body, or one short line on why there is none.</summary>
public sealed record FetchAnswer(string? Body, string? Problem);

/// <summary>The network side of the usage panel's figures, so every rule around it is tested without one.</summary>
public interface IUsageFetcher
{
    FetchAnswer FetchClaude(string accessToken);

    FetchAnswer FetchCodex(string accessToken, string? accountId);

    TokenGrant RenewClaude(string refreshToken, string scopes);
}

/// <summary>
/// The calls the CLIs' own usage screens make, read from their binaries (Claude Code 2.1.318, Codex 0.166; the agent-manager skill,
/// *Fetched usage*). Each sends only the account's own token, and reads.
/// </summary>
public sealed class HttpUsageFetcher : IUsageFetcher
{
    private const string CLAUDE_USAGE_URL = "https://api.anthropic.com/api/oauth/usage";

    private const string CLAUDE_TOKEN_URL = "https://platform.claude.com/v1/oauth/token";

    /// <summary>Claude Code's own OAuth client: a refresh token only renews under the client that issued it.</summary>
    private const string CLAUDE_CLIENT_ID = "9d1c250a-e61b-44d9-88ed-5944d1962f5e";

    private const string CLAUDE_OAUTH_BETA = "oauth-2025-04-20";

    private const string CODEX_USAGE_URL = "https://chatgpt.com/backend-api/wham/usage";

    private const string CODEX_ACCOUNT_HEADER = "ChatGPT-Account-Id";

    private const string USER_AGENT = "agent-manager";

    /// <summary>How a refusal to go faster reads, so the caller can wait before the next round.</summary>
    public const string SLOW_DOWN = "asked to slow down";

    private const int MAX_ERROR_TEXT = 80;

    private static readonly HttpClient HTTP = new() { Timeout = TimeSpan.FromSeconds(15) };

    public FetchAnswer FetchClaude(string accessToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, CLAUDE_USAGE_URL);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Add("anthropic-beta", CLAUDE_OAUTH_BETA);
        return Send(request, "Anthropic");
    }

    public FetchAnswer FetchCodex(string accessToken, string? accountId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, CODEX_USAGE_URL);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        if (accountId is not null)
        {
            request.Headers.Add(CODEX_ACCOUNT_HEADER, accountId);
        }

        return Send(request, "OpenAI");
    }

    public TokenGrant RenewClaude(string refreshToken, string scopes)
    {
        var body = new JsonObject
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["client_id"] = CLAUDE_CLIENT_ID,
        };
        if (scopes.Length > 0)
        {
            body["scope"] = scopes;
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, CLAUDE_TOKEN_URL) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        var answer = Send(request, "Anthropic's login server");
        if (answer.Body is null)
        {
            return new TokenGrant(null, null, 0, null, null, "could not renew its login: " + answer.Problem);
        }

        try
        {
            var grant = JsonNode.Parse(answer.Body);
            var access = grant?["access_token"]?.GetValue<string>();
            var seconds = grant?["expires_in"]?.GetValue<long>() ?? 0;
            return access is null || seconds <= 0
                ? new TokenGrant(null, null, 0, null, null, "its login renewal came back without a token")
                : new TokenGrant(access, grant?["refresh_token"]?.GetValue<string>(), seconds, grant?["refresh_token_expires_in"]?.GetValue<long>(), grant?["scope"]?.GetValue<string>(), null);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException)
        {
            return new TokenGrant(null, null, 0, null, null, "its login renewal came back unreadable");
        }
    }

    private static FetchAnswer Send(HttpRequestMessage request, string who)
    {
        request.Headers.UserAgent.ParseAdd(USER_AGENT);
        try
        {
            using var response = HTTP.Send(request);
            using var reader = new StreamReader(response.Content.ReadAsStream());
            var text = reader.ReadToEnd();
            return response.IsSuccessStatusCode ? new FetchAnswer(text, null) : new FetchAnswer(null, Refusal(response, text, who));
        }
        catch (TaskCanceledException)
        {
            return new FetchAnswer(null, $"{who} did not answer in time");
        }
        catch (HttpRequestException exception)
        {
            return new FetchAnswer(null, $"could not reach {who} ({Words(exception.HttpRequestError)})");
        }
        catch (IOException exception)
        {
            return new FetchAnswer(null, $"could not reach {who}: {Transcripts.Json.OneLine(exception.Message, MAX_ERROR_TEXT)}");
        }
    }

    private static string Words(HttpRequestError error)
    {
        return error switch
        {
            HttpRequestError.ConnectionError => "no connection",
            HttpRequestError.NameResolutionError => "its address did not resolve",
            HttpRequestError.SecureConnectionError => "the secure connection failed",
            HttpRequestError.ProxyTunnelError => "the proxy failed",
            _ => "the request failed",
        };
    }

    private static string Refusal(HttpResponseMessage response, string text, string who)
    {
        var code = (int)response.StatusCode;
        return response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => $"{who} rejected its login ({code})",
            HttpStatusCode.TooManyRequests => $"{who} {SLOW_DOWN} ({code}); trying again later",
            _ => $"{who} answered {code}: {Transcripts.Json.OneLine(ErrorText(text), MAX_ERROR_TEXT)}",
        };
    }

    /// <summary>The error's own message when the body is JSON with one, else the body; never anything the request sent.</summary>
    private static string ErrorText(string text)
    {
        try
        {
            var error = JsonNode.Parse(text)?["error"];
            return error switch
            {
                JsonValue value when value.TryGetValue<string>(out var said) => said,
                JsonObject detail => detail["message"]?.ToString() ?? detail["type"]?.ToString() ?? text,
                _ => text,
            };
        }
        catch (JsonException)
        {
            return text;
        }
    }
}
