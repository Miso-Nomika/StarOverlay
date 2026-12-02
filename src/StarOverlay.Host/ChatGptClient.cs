using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using StarOverlay.Core;
using StarOverlay.Framework;

namespace StarOverlay.Host;

/// <summary>
/// ChatGPT through "Sign in with ChatGPT" (ChatGPT plan usage for open-source apps), as OpenAI's documentation describes it: the system browser opens the
/// authorize page (PKCE S256, a loopback callback on 127.0.0.1), the first sign-in registers the app (dynamic_agent_client) and later ones reuse the issued
/// client id; the code is exchanged for tokens, the ID token is checked against OpenAI's keys and the plan scope must be granted. Lines go to the Responses
/// API (store false, stream true). The credentials are kept encrypted with DPAPI and refreshed before they run out; tokens are never logged.
/// </summary>
internal sealed class ChatGptClient : ICloudClient
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };
    private static readonly SemaphoreSlim RefreshGate = new(1, 1);
    private static readonly ChatGptProtocol.ReasoningPolicy Reasoning = new();
    private ChatGptCredential _credential;
    private int _picked; // the model was picked from the account's list in this run (once at start or after a sign-in)

    public ChatGptClient()
    {
        _credential = Load();
        Publish();
        if (_credential.SignedIn) _ = Task.Run(PickOnStart); // the list may have changed since the last run: the lightest model is picked again
    }

    private async Task PickOnStart()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await PickModel(await AccessToken(timeout.Token), timeout.Token);
        }
        catch (Exception)
        {
            // no connection now: the first translation picks it
        }
    }

    public CloudBackend Backend => CloudTranslation.ChatGpt;

    private static string CredentialPath => Path.Combine(AppStorage.Root(), "chatgpt-credential.dat");

    // ---- translation

    public async Task<string> Translate(string text, string prompt, CancellationToken cancel)
    {
        var token = await AccessToken(cancel);
        if (Backend.Model.Length == 0 || Volatile.Read(ref _picked) == 0) await PickModel(token, cancel);
        while (true)
        {
            var reasoning = Reasoning.Send;
            using var request = new HttpRequestMessage(HttpMethod.Post, ChatGptProtocol.ResponsesEndpoint)
            {
                Content = new StringContent(ChatGptProtocol.ResponsesBody(Backend.Model, text, prompt, reasoning), Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel);
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(cancel);
                if (reasoning && Reasoning.RetryWithout((int)response.StatusCode, body)) continue; // once more without reasoning, and never again with it
                throw new CloudFailure(ChatGptProtocol.FailureOf((int)response.StatusCode, ChatGptProtocol.ErrorCode(body)));
            }

            return await Read(response, cancel);
        }
    }

    private static async Task<string> Read(HttpResponseMessage response, CancellationToken cancel)
    {
        var result = ChatGptProtocol.ReadStream(await Lines(response, cancel));
        if (!result.Completed) throw new CloudFailure(ChatGptProtocol.FailureOf(0, result.FailureCode));
        return result.Text;
    }

    private static async Task<List<string>> Lines(HttpResponseMessage response, CancellationToken cancel)
    {
        var lines = new List<string>();
        await using var stream = await response.Content.ReadAsStreamAsync(cancel);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (await reader.ReadLineAsync(cancel) is { } line) lines.Add(line);
        return lines;
    }

    /// <summary>The model: of the account's models shown in lists, the lightest family (luna, terra, sol), else the first; picked again each run and after a sign-in.</summary>
    private async Task PickModel(string token, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ChatGptProtocol.ModelsEndpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await Http.SendAsync(request, cancel);
        var body = await response.Content.ReadAsStringAsync(cancel);
        if (!response.IsSuccessStatusCode) throw new CloudFailure(ChatGptProtocol.FailureOf((int)response.StatusCode, ChatGptProtocol.ErrorCode(body)));
        var model = ChatGptProtocol.PickModel(body);
        if (model.Length == 0) throw new CloudFailure(CloudState.Failed);
        _credential.Model = model;
        Backend.Model = model;
        Volatile.Write(ref _picked, 1);
        Save();
    }

    /// <summary>A usable access token, refreshed shortly before it runs out (one refresh at a time: the refresh token rotates).</summary>
    private async Task<string> AccessToken(CancellationToken cancel)
    {
        if (!_credential.SignedIn) throw new CloudFailure(CloudState.KeyError);
        if (_credential.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(5)) return _credential.AccessToken;
        await RefreshGate.WaitAsync(cancel);
        try
        {
            if (_credential.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(5)) return _credential.AccessToken;
            var (status, body) = await PostForm(ChatGptProtocol.TokenEndpoint, new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["client_id"] = _credential.ClientId,
                ["refresh_token"] = _credential.RefreshToken,
                ["resource"] = ChatGptProtocol.Resource,
            }, cancel);
            if (status != 200)
            {
                if (ChatGptProtocol.RefreshTokenDead(ChatGptProtocol.ErrorCode(body)))
                {
                    _credential.ClearTokens(); // unusable: the user signs in again (with the kept client id)
                    Save();
                    Publish();
                    Backend.Changed();
                    throw new CloudFailure(CloudState.KeyError);
                }

                throw new CloudFailure(status >= 500 ? CloudState.NetworkError : CloudState.Failed);
            }

            _credential.Take(ChatGptProtocol.ReadToken(body), DateTimeOffset.UtcNow);
            Save();
            return _credential.AccessToken;
        }
        finally
        {
            RefreshGate.Release();
        }
    }

    // ---- sign-in

    public async Task Check(CancellationToken cancel)
    {
        if (string.IsNullOrEmpty(_credential.HostId))
        {
            _credential.HostId = ChatGptProtocol.NewHostId(); // chosen and kept before the first sign-in
            Save();
        }

        var state = ChatGptProtocol.RandomToken();
        var nonce = ChatGptProtocol.RandomToken();
        var verifier = ChatGptProtocol.RandomToken();
        var listener = Listen(out var port);
        try
        {
            var redirect = ChatGptProtocol.RedirectUri(port);
            var issued = _credential.ClientId;
            OpenBrowser(ChatGptProtocol.AuthorizeUrl(issued, _credential.HostId, redirect, state, nonce, ChatGptProtocol.Challenge(verifier), _credential.IdToken));
            var callback = await WaitForCallback(listener, state, cancel);
            if (callback.TryGetValue("error", out _)) throw new CloudFailure(CloudState.SignInFailed); // declined (access_denied) or another OAuth error
            var returned = callback.GetValueOrDefault("client_id", "");
            string clientId;
            if (issued.Length == 0)
            {
                if (returned.Length == 0 || returned == ChatGptProtocol.FirstClientId) throw new CloudFailure(CloudState.SignInFailed); // registration incomplete
                clientId = returned;
            }
            else
            {
                if (returned.Length > 0 && returned != issued) throw new CloudFailure(CloudState.SignInFailed); // never replace the registration
                clientId = issued;
            }

            var code = callback.GetValueOrDefault("code", "");
            if (code.Length == 0) throw new CloudFailure(CloudState.SignInFailed);
            var (status, body) = await PostForm(ChatGptProtocol.TokenEndpoint, new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["client_id"] = clientId,
                ["code"] = code,
                ["code_verifier"] = verifier,
                ["redirect_uri"] = redirect,
                ["resource"] = ChatGptProtocol.Resource,
            }, cancel);
            if (status != 200) throw new CloudFailure(CloudState.SignInFailed);
            var answer = ChatGptProtocol.ReadToken(body);
            var (issuer, jwks) = await Keys(cancel);
            var identity = ChatGptProtocol.Validate(answer.IdToken, jwks, issuer, clientId, nonce, DateTimeOffset.UtcNow);
            if (identity is null) throw new CloudFailure(CloudState.SignInFailed);
            if (_credential.Subject.Length > 0 && issued.Length > 0 && identity.Subject != _credential.Subject) throw new CloudFailure(CloudState.SignInFailed); // another account
            if (!answer.Scope.Split(' ').Contains(ChatGptProtocol.PlanScope)) throw new CloudFailure(CloudState.SignInFailed); // plan usage not granted

            _credential.ClientId = clientId;
            _credential.Subject = identity.Subject;
            _credential.Email = identity.Email;
            _credential.Take(answer, DateTimeOffset.UtcNow);
            Save();
            Publish();
            Backend.Changed();
            await PickModel(_credential.AccessToken, cancel);
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>Signs out: the renewable session is revoked, then the tokens are cleared here (the client id and host id stay for a later sign-in).</summary>
    public async Task SignOut()
    {
        if (_credential.RefreshToken.Length > 0 && _credential.ClientId.Length > 0)
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    var endpoint = await Revocation(CancellationToken.None);
                    var (status, _) = await PostForm(endpoint, new Dictionary<string, string>
                    {
                        ["token"] = _credential.RefreshToken,
                        ["token_type_hint"] = "refresh_token",
                        ["client_id"] = _credential.ClientId,
                    }, CancellationToken.None);
                    if (status < 500) break;
                }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
                {
                }

                await Task.Delay(1000 * (attempt + 1));
            }
        }

        _credential.ClearTokens();
        Save();
        Publish();
        Backend.Report(CloudState.None);
        Backend.Changed();
    }

    private static async Task<(string Issuer, string Jwks)> Keys(CancellationToken cancel)
    {
        using var config = JsonDocument.Parse(await Http.GetStringAsync(ChatGptProtocol.Configuration, cancel));
        var issuer = config.RootElement.TryGetProperty("issuer", out var i) ? i.GetString() ?? ChatGptProtocol.Issuer : ChatGptProtocol.Issuer;
        var jwksUri = config.RootElement.GetProperty("jwks_uri").GetString()!;
        return (issuer, await Http.GetStringAsync(jwksUri, cancel));
    }

    private static async Task<string> Revocation(CancellationToken cancel)
    {
        using var config = JsonDocument.Parse(await Http.GetStringAsync(ChatGptProtocol.Configuration, cancel));
        return config.RootElement.GetProperty("revocation_endpoint").GetString()!;
    }

    private static async Task<(int Status, string Body)> PostForm(string url, Dictionary<string, string> form, CancellationToken cancel)
    {
        using var response = await Http.PostAsync(url, new FormUrlEncodedContent(form), cancel);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(cancel));
    }

    /// <summary>The loopback listener on 127.0.0.1: port 1455 when free, else any free port (only the port of the callback may change).</summary>
    private static TcpListener Listen(out int port)
    {
        foreach (var candidate in new[] { ChatGptProtocol.DefaultPort, 0 })
        {
            try
            {
                var listener = new TcpListener(IPAddress.Loopback, candidate);
                listener.Start();
                port = ((IPEndPoint)listener.LocalEndpoint).Port;
                return listener;
            }
            catch (SocketException) when (candidate != 0)
            {
            }
        }

        throw new CloudFailure(CloudState.SignInFailed);
    }

    /// <summary>Waits for the browser to come back to /auth/callback with this attempt's state; other requests (an icon) are answered and ignored.</summary>
    private static async Task<Dictionary<string, string>> WaitForCallback(TcpListener listener, string state, CancellationToken cancel)
    {
        while (true)
        {
            using var socket = await listener.AcceptTcpClientAsync(cancel);
            await using var stream = socket.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, false, 4096, leaveOpen: true);
            var requestLine = await reader.ReadLineAsync(cancel) ?? "";
            var parts = requestLine.Split(' ');
            var target = parts.Length >= 2 ? parts[1] : "";
            var isCallback = target.StartsWith(ChatGptProtocol.CallbackPath + "?", StringComparison.Ordinal);
            var values = isCallback ? ChatGptProtocol.Query(target) : [];
            var ours = isCallback && values.GetValueOrDefault("state") == state;
            var page = ours
                ? (values.ContainsKey("error") ? "로그인하지 않았습니다. 창을 닫고 게임으로 돌아가세요." : "로그인이 끝났습니다. 창을 닫고 게임으로 돌아가세요.")
                : "";
            var html = Encoding.UTF8.GetBytes("<!doctype html><meta charset=\"utf-8\"><title>StarOverlay</title><p style=\"font-family:sans-serif\">" + page + "</p>");
            var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {(ours ? "200 OK" : "404 Not Found")}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {html.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(head, cancel);
            await stream.WriteAsync(html, cancel);
            if (ours) return values;
        }
    }

    /// <summary>Opens the system browser in front of the game: an Alt tap lets this background service hand the foreground on, as the prompt window does.</summary>
    private static void OpenBrowser(string url)
    {
        try
        {
            keybd_event(0x12, 0, 0, UIntPtr.Zero);
            AllowSetForegroundWindow(-1);
            keybd_event(0x12, 0, 2, UIntPtr.Zero);
        }
        catch (Exception)
        {
        }

        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);

    // ---- storage

    private static ChatGptCredential Load()
    {
        try
        {
            return File.Exists(CredentialPath) ? ChatGptCredential.Unprotect(File.ReadAllText(CredentialPath)) : new ChatGptCredential();
        }
        catch (IOException)
        {
            return new ChatGptCredential();
        }
    }

    /// <summary>Written whole through a temporary file (never half a record).</summary>
    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CredentialPath)!);
            var temp = CredentialPath + ".tmp";
            File.WriteAllText(temp, _credential.Protect());
            File.Move(temp, CredentialPath, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void Publish()
    {
        Backend.SignedIn = _credential.SignedIn;
        Backend.Model = _credential.SignedIn ? _credential.Model : "";
    }
}
