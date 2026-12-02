using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace StarOverlay.Framework;

/// <summary>
/// The pieces of the cloud translators that need no network (so they can be tested): the Gemini request and answer, and for ChatGPT the PKCE values, the
/// authorize address, the token answer, the ID-token check, the model list, the answer stream and the stored credentials. The service sends the requests.
/// </summary>
public static class GeminiProtocol
{
    public const string Endpoint = "https://generativelanguage.googleapis.com/v1beta/models/";

    /// <summary>The generateContent body: the prompt as systemInstruction, the chat line as the user's content, little thinking (a short line).</summary>
    public static string RequestBody(string text, string prompt)
    {
        var body = new Dictionary<string, object>
        {
            ["contents"] = new[] { new { role = "user", parts = new[] { new { text } } } },
            ["generationConfig"] = new { thinkingConfig = new { thinkingLevel = "LOW" } },
        };
        if (!string.IsNullOrWhiteSpace(prompt)) body["systemInstruction"] = new { parts = new[] { new { text = prompt } } };
        return JsonSerializer.Serialize(body);
    }

    /// <summary>The text of the first candidate when it finished normally (finishReason STOP); thought parts are left out. "" otherwise.</summary>
    public static string ReadAnswer(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("candidates", out var candidates) || candidates.ValueKind != JsonValueKind.Array || candidates.GetArrayLength() == 0) return "";
        var first = candidates[0];
        if (!first.TryGetProperty("finishReason", out var reason) || reason.GetString() != "STOP") return "";
        if (!first.TryGetProperty("content", out var content) || !content.TryGetProperty("parts", out var parts) || parts.ValueKind != JsonValueKind.Array) return "";
        var text = new StringBuilder();
        foreach (var part in parts.EnumerateArray())
        {
            if (part.TryGetProperty("thought", out var thought) && thought.ValueKind == JsonValueKind.True) continue;
            if (part.TryGetProperty("text", out var piece)) text.Append(piece.GetString());
        }

        return text.ToString();
    }

    /// <summary>What a refused request means: a key error (400 with an API key reason, 401, 403), a rate limit (429), or another failure.</summary>
    public static CloudState FailureOf(int status, string body) => status switch
    {
        401 or 403 => CloudState.KeyError,
        400 when body.Contains("API_KEY", StringComparison.Ordinal) || body.Contains("API key", StringComparison.OrdinalIgnoreCase) => CloudState.KeyError,
        429 => CloudState.RateLimited,
        _ => CloudState.Failed,
    };
}

/// <summary>Sign in with ChatGPT (ChatGPT plan usage for open-source apps), as OpenAI's documentation describes it.</summary>
public static class ChatGptProtocol
{
    public const string AuthorizeEndpoint = "https://auth.openai.com/api/accounts/authorize";
    public const string TokenEndpoint = "https://auth.openai.com/api/accounts/oauth/token";
    public const string Configuration = "https://auth.openai.com/.well-known/openid-configuration";
    public const string Issuer = "https://auth.openai.com";
    public const string Resource = "https://api.openai.com/v1";
    public const string ResponsesEndpoint = "https://api.openai.com/v1/responses";
    public const string ModelsEndpoint = "https://api.openai.com/v1/models";
    public const string FirstClientId = "dynamic_agent_client";
    public const string AgentName = "StarOverlay";
    public const string Scopes = "openid profile email offline_access resource.invoke chatgpt.tokens.use.direct";
    public const string PlanScope = "chatgpt.tokens.use.direct";
    public const int DefaultPort = 1455;
    public const string CallbackPath = "/auth/callback";

    public static string RedirectUri(int port) => $"http://127.0.0.1:{port}{CallbackPath}";

    /// <summary>A fresh random value (state, nonce, PKCE verifier): 32 random bytes as base64url.</summary>
    public static string RandomToken() => Base64Url(RandomNumberGenerator.GetBytes(32));

    /// <summary>The PKCE challenge: the base64url SHA-256 of the verifier, without padding (S256).</summary>
    public static string Challenge(string verifier) => Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    public static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] FromBase64Url(string text)
    {
        var s = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s + new string('=', (4 - s.Length % 4) % 4));
    }

    /// <summary>A new host id for this PC (urn:uuid:, made once and kept).</summary>
    public static string NewHostId() => "urn:uuid:" + Guid.NewGuid().ToString("D");

    /// <summary>
    /// The authorize address. First time: client_id=dynamic_agent_client with agent_name_hint. Later: the issued client id (no agent name), with the kept
    /// ID token as id_token_hint. Every value URL-encoded.
    /// </summary>
    public static string AuthorizeUrl(string? issuedClientId, string hostId, string redirectUri, string state, string nonce, string challenge, string? idTokenHint = null)
    {
        var first = string.IsNullOrEmpty(issuedClientId);
        var query = new List<(string, string)> { ("client_id", first ? FirstClientId : issuedClientId!) };
        if (first) query.Add(("agent_name_hint", AgentName));
        query.Add(("ext_agent_host_id", hostId));
        if (!first && !string.IsNullOrEmpty(idTokenHint)) query.Add(("id_token_hint", idTokenHint));
        query.Add(("response_type", "code"));
        query.Add(("redirect_uri", redirectUri));
        query.Add(("scope", Scopes));
        query.Add(("resource", Resource));
        query.Add(("state", state));
        query.Add(("nonce", nonce));
        query.Add(("code_challenge_method", "S256"));
        query.Add(("code_challenge", challenge));
        return AuthorizeEndpoint + "?" + string.Join("&", query.Select(pair => pair.Item1 + "=" + Uri.EscapeDataString(pair.Item2)));
    }

    /// <summary>The query values of a callback address ("/auth/callback?code=..&amp;state=..").</summary>
    public static Dictionary<string, string> Query(string pathAndQuery)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var at = pathAndQuery.IndexOf('?');
        if (at < 0) return values;
        foreach (var pair in pathAndQuery[(at + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var cut = pair.IndexOf('=');
            var name = Uri.UnescapeDataString((cut < 0 ? pair : pair[..cut]).Replace('+', ' '));
            values[name] = cut < 0 ? "" : Uri.UnescapeDataString(pair[(cut + 1)..].Replace('+', ' '));
        }

        return values;
    }

    /// <summary>The fields of a token answer (code exchange or refresh).</summary>
    public sealed record TokenAnswer(string AccessToken, string RefreshToken, string IdToken, int ExpiresIn, string Scope);

    public static TokenAnswer ReadToken(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        string Text(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
        var expires = root.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out var seconds) ? seconds : 3600;
        return new TokenAnswer(Text("access_token"), Text("refresh_token"), Text("id_token"), expires, Text("scope"));
    }

    /// <summary>The machine-readable error code of a refused token or API request ("error" as a string, or error.code); "" when none.</summary>
    public static string ErrorCode(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("error", out var error)) return "";
            if (error.ValueKind == JsonValueKind.String) return error.GetString() ?? "";
            return error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String ? code.GetString() ?? "" : "";
        }
        catch (JsonException)
        {
            return "";
        }
    }

    /// <summary>Refresh errors after which the refresh token cannot be used any more (the user signs in again).</summary>
    public static bool RefreshTokenDead(string code) =>
        code is "invalid_grant" or "invalid_refresh_token" or "token_expired" or "refresh_token_expired" or "refresh_token_invalidated" or "refresh_token_reused";

    /// <summary>The model families from the lightest (cheapest) up: a chat line needs no more than the lightest the account offers.</summary>
    static readonly string[] Families = ["-luna", "-terra", "-sol"];

    /// <summary>
    /// The model to translate with, of the account's models shown in lists (visibility "list", in the server's order): the lightest family there is
    /// (gpt-…-luna, then -terra, then -sol; the newest version within it), else the first listed.
    /// </summary>
    public static string PickModel(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array) return "";
        var listed = models.EnumerateArray()
            .Where(model => model.TryGetProperty("visibility", out var v) && v.GetString() == "list" && model.TryGetProperty("slug", out _))
            .Select(model => model.GetProperty("slug").GetString() ?? "")
            .Where(slug => slug.Length > 0)
            .ToList();
        foreach (var family in Families)
        {
            var newest = listed
                .Where(slug => slug.StartsWith("gpt-", StringComparison.OrdinalIgnoreCase) && slug.Contains(family, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(VersionOf)
                .FirstOrDefault();
            if (newest is not null) return newest;
        }

        return listed.FirstOrDefault() ?? "";
    }

    /// <summary>The version in a model id ("gpt-6.2-sol" → 6.2, "gpt-6-luna" → 6); 0 when there is none.</summary>
    public static Version VersionOf(string slug)
    {
        var rest = slug.StartsWith("gpt-", StringComparison.OrdinalIgnoreCase) ? slug[4..] : slug;
        var number = new string(rest.TakeWhile(c => char.IsDigit(c) || c == '.').ToArray()).Trim('.');
        if (number.Length == 0) return new Version(0, 0);
        if (!number.Contains('.')) number += ".0";
        return Version.TryParse(number, out var version) ? version : new Version(0, 0);
    }

    /// <summary>How hard the model thinks: none for the light families (luna, terra), low for the others.</summary>
    public static string ReasoningEffort(string model) =>
        model.Contains("-luna", StringComparison.OrdinalIgnoreCase) || model.Contains("-terra", StringComparison.OrdinalIgnoreCase) ? "none" : "low";

    /// <summary>
    /// The Responses request: the prompt as instructions, the line as the user's input, store false and stream true, and (unless the server refused it before)
    /// the reasoning effort. Nothing the preview does not allow.
    /// </summary>
    public static string ResponsesBody(string model, string text, string prompt, bool reasoning = true)
    {
        var body = new Dictionary<string, object> { ["model"] = model };
        if (!string.IsNullOrWhiteSpace(prompt)) body["instructions"] = prompt;
        body["input"] = new[] { new { role = "user", content = text } };
        if (reasoning) body["reasoning"] = new { effort = ReasoningEffort(model) };
        body["store"] = false;
        body["stream"] = true;
        return JsonSerializer.Serialize(body);
    }

    /// <summary>
    /// Whether the reasoning field is sent. The sign-in docs neither allow nor forbid it: when a request is refused with a 400 that names reasoning or an
    /// unsupported parameter, the same request is sent once more without it, and it is left out from then on (for this run of the service).
    /// </summary>
    public sealed class ReasoningPolicy
    {
        int _omit;

        public bool Send => Volatile.Read(ref _omit) == 0;

        /// <summary>True when a refused request should be sent again without reasoning (it then stays off).</summary>
        public bool RetryWithout(int status, string body)
        {
            if (!Send || status != 400) return false;
            if (!(body.Contains("reasoning", StringComparison.OrdinalIgnoreCase) || body.Contains("unsupported_parameter", StringComparison.OrdinalIgnoreCase) || body.Contains("unsupported parameter", StringComparison.OrdinalIgnoreCase))) return false;
            Volatile.Write(ref _omit, 1);
            return true;
        }
    }

    /// <summary>What a Responses stream ended with.</summary>
    public sealed record StreamResult(bool Completed, string Text, string FailureCode);

    /// <summary>Reads a server-sent event stream: the text deltas until response.completed; response.failed / incomplete / error end it without a translation.</summary>
    public static StreamResult ReadStream(IEnumerable<string> lines)
    {
        var text = new StringBuilder();
        foreach (var raw in lines)
        {
            if (!raw.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = raw[5..].Trim();
            if (data.Length == 0 || data == "[DONE]") continue;
            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(data);
            }
            catch (JsonException)
            {
                continue;
            }

            using (doc)
            {
                var root = doc.RootElement;
                var type = root.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
                switch (type)
                {
                    case "response.output_text.delta":
                        if (root.TryGetProperty("delta", out var delta)) text.Append(delta.GetString());
                        break;
                    case "response.completed":
                        return new StreamResult(true, text.ToString(), "");
                    case "response.failed":
                        var code = root.TryGetProperty("response", out var response) && response.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out var c) ? c.GetString() ?? "" : "";
                        return new StreamResult(false, "", code.Length > 0 ? code : "response.failed");
                    case "response.incomplete":
                    case "error":
                        return new StreamResult(false, "", type);
                }
            }
        }

        return new StreamResult(false, "", "stream ended");
    }

    /// <summary>What a failed request means for the translator (status before the stream, or the code of a failed stream).</summary>
    public static CloudState FailureOf(int status, string code) => code switch
    {
        "subscription_sharing_usage_limit_exceeded" => CloudState.RateLimited,
        "subscription_sharing_invalid_user" => CloudState.KeyError,
        _ => status switch
        {
            401 => CloudState.KeyError,
            429 => CloudState.RateLimited,
            _ => CloudState.Failed,
        },
    };

    /// <summary>The verified identity of an ID token.</summary>
    public sealed record Identity(string Subject, string Email);

    /// <summary>
    /// Checks an ID token: RS256 signature against the published keys (JWKS), issuer, audience (the issued client id), expiry and the nonce of this attempt.
    /// Null when any of it does not hold.
    /// </summary>
    public static Identity? Validate(string idToken, string jwksJson, string issuer, string clientId, string nonce, DateTimeOffset now)
    {
        try
        {
            var parts = idToken.Split('.');
            if (parts.Length != 3) return null;
            using var header = JsonDocument.Parse(FromBase64Url(parts[0]));
            if (header.RootElement.GetProperty("alg").GetString() != "RS256") return null;
            var kid = header.RootElement.TryGetProperty("kid", out var k) ? k.GetString() : null;
            using var jwks = JsonDocument.Parse(jwksJson);
            var key = jwks.RootElement.GetProperty("keys").EnumerateArray()
                .FirstOrDefault(item => item.TryGetProperty("kty", out var kty) && kty.GetString() == "RSA" && (kid is null || (item.TryGetProperty("kid", out var id) && id.GetString() == kid)));
            if (key.ValueKind != JsonValueKind.Object) return null;
            using var rsa = RSA.Create();
            rsa.ImportParameters(new RSAParameters { Modulus = FromBase64Url(key.GetProperty("n").GetString()!), Exponent = FromBase64Url(key.GetProperty("e").GetString()!) });
            if (!rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), FromBase64Url(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) return null;
            using var payload = JsonDocument.Parse(FromBase64Url(parts[1]));
            var claims = payload.RootElement;
            if (claims.GetProperty("iss").GetString() != issuer) return null;
            var aud = claims.GetProperty("aud");
            var audiences = aud.ValueKind == JsonValueKind.Array ? aud.EnumerateArray().Select(a => a.GetString()).ToList() : [aud.GetString()];
            if (!audiences.Contains(clientId)) return null;
            if (claims.GetProperty("exp").GetInt64() <= now.ToUnixTimeSeconds()) return null;
            if (!claims.TryGetProperty("nonce", out var n) || n.GetString() != nonce) return null;
            var subject = claims.GetProperty("sub").GetString() ?? "";
            if (subject.Length == 0) return null;
            return new Identity(subject, claims.TryGetProperty("email", out var email) ? email.GetString() ?? "" : "");
        }
        catch (Exception ex) when (ex is JsonException or FormatException or KeyNotFoundException or InvalidOperationException or CryptographicException)
        {
            return null;
        }
    }
}

/// <summary>The ChatGPT sign-in kept on this PC (encrypted with DPAPI): the issued client id and host id stay after a sign-out, the tokens do not.</summary>
public sealed class ChatGptCredential
{
    [JsonPropertyName("client_id")] public string ClientId { get; set; } = "";
    [JsonPropertyName("ext_agent_host_id")] public string HostId { get; set; } = "";
    [JsonPropertyName("subject")] public string Subject { get; set; } = "";
    [JsonPropertyName("email")] public string Email { get; set; } = "";
    [JsonPropertyName("id_token")] public string IdToken { get; set; } = "";
    [JsonPropertyName("access_token")] public string AccessToken { get; set; } = "";
    [JsonPropertyName("refresh_token")] public string RefreshToken { get; set; } = "";
    [JsonPropertyName("expires_at")] public DateTimeOffset ExpiresAt { get; set; }
    [JsonPropertyName("scope")] public string Scope { get; set; } = "";
    [JsonPropertyName("model")] public string Model { get; set; } = "";

    [JsonIgnore] public bool SignedIn => RefreshToken.Length > 0 && AccessToken.Length > 0 && Scope.Split(' ').Contains(ChatGptProtocol.PlanScope);

    public void ClearTokens()
    {
        IdToken = "";
        AccessToken = "";
        RefreshToken = "";
        Scope = "";
        ExpiresAt = default;
    }

    /// <summary>Stores the token answer together (access token, rotating refresh token, scope, expiry).</summary>
    public void Take(ChatGptProtocol.TokenAnswer answer, DateTimeOffset now)
    {
        AccessToken = answer.AccessToken;
        if (answer.RefreshToken.Length > 0) RefreshToken = answer.RefreshToken;
        if (answer.IdToken.Length > 0) IdToken = answer.IdToken;
        if (answer.Scope.Length > 0) Scope = answer.Scope;
        ExpiresAt = now.AddSeconds(answer.ExpiresIn);
    }

    public string Protect() => SecretStore.Protect(JsonSerializer.Serialize(this));

    public static ChatGptCredential Unprotect(string? stored)
    {
        var json = SecretStore.Unprotect(stored);
        if (json.Length == 0) return new ChatGptCredential();
        try
        {
            return JsonSerializer.Deserialize<ChatGptCredential>(json) ?? new ChatGptCredential();
        }
        catch (JsonException)
        {
            return new ChatGptCredential();
        }
    }
}
