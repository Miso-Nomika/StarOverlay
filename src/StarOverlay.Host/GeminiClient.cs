using System.Net.Http;
using System.Text;
using StarOverlay.Framework;

namespace StarOverlay.Host;

/// <summary>
/// Gemini Flash through the documented REST endpoint (Google has no official .NET SDK for the Gemini API): generateContent with the key in the
/// x-goog-api-key header, the prompt as systemInstruction and the line as the user's content.
/// </summary>
internal sealed class GeminiClient : ICloudClient
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };

    public CloudBackend Backend => CloudTranslation.Gemini;

    public async Task<string> Translate(string text, string prompt, CancellationToken cancel) =>
        GeminiProtocol.ReadAnswer(await Send(GeminiProtocol.RequestBody(text, prompt), cancel));

    public Task Check(CancellationToken cancel) => Send(GeminiProtocol.RequestBody("hi", ""), cancel);

    public Task SignOut() => Task.CompletedTask;

    private async Task<string> Send(string body, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, GeminiProtocol.Endpoint + Backend.Model + ":generateContent")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("x-goog-api-key", Backend.Key);
        using var response = await Http.SendAsync(request, cancel);
        var json = await response.Content.ReadAsStringAsync(cancel);
        if (!response.IsSuccessStatusCode) throw new CloudFailure(GeminiProtocol.FailureOf((int)response.StatusCode, json));
        return json;
    }
}
