using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Messages;
using StarOverlay.Framework;

namespace StarOverlay.Host;

/// <summary>Claude Haiku through the official Anthropic SDK: the prompt as the system prompt, effort low (a short chat line), max_tokens 1024.</summary>
internal sealed class ClaudeClient : ICloudClient
{
    private const int MaxTokens = 1024;
    private readonly object _gate = new();
    private AnthropicClient? _client;
    private string _clientKey = "";

    public CloudBackend Backend => CloudTranslation.Claude;

    public async Task<string> Translate(string text, string prompt, CancellationToken cancel)
    {
        var parameters = string.IsNullOrWhiteSpace(prompt)
            ? new MessageCreateParams
            {
                Model = Backend.Model,
                MaxTokens = MaxTokens,
                OutputConfig = new OutputConfig { Effort = Effort.Low },
                Messages = [new UserMessageParam { Content = text }],
            }
            : new MessageCreateParams
            {
                Model = Backend.Model,
                MaxTokens = MaxTokens,
                System = prompt,
                OutputConfig = new OutputConfig { Effort = Effort.Low },
                Messages = [new UserMessageParam { Content = text }],
            };
        var response = await Send(parameters, cancel);
        if (response.StopReason != "end_turn") return ""; // cut off or refused: no translation rather than a broken one
        return string.Concat(response.Content.Select(block => block.Value).OfType<TextBlock>().Select(block => block.Text));
    }

    public Task Check(CancellationToken cancel) => Send(new MessageCreateParams
    {
        Model = Backend.Model,
        MaxTokens = 16,
        OutputConfig = new OutputConfig { Effort = Effort.Low },
        Messages = [new UserMessageParam { Content = "hi" }],
    }, cancel);

    public Task SignOut() => Task.CompletedTask;

    private async Task<Anthropic.Models.Messages.Message> Send(MessageCreateParams parameters, CancellationToken cancel)
    {
        try
        {
            return await Client().Messages.Create(parameters, cancel);
        }
        catch (Exception ex) when (ex is AnthropicUnauthorizedException or AnthropicForbiddenException)
        {
            throw new CloudFailure(CloudState.KeyError);
        }
        catch (AnthropicRateLimitException)
        {
            throw new CloudFailure(CloudState.RateLimited);
        }
        catch (AnthropicIOException)
        {
            throw new CloudFailure(CloudState.NetworkError);
        }
        catch (AnthropicApiException)
        {
            throw new CloudFailure(CloudState.Failed);
        }
    }

    /// <summary>The client for the registered key (made again when the key changes).</summary>
    private AnthropicClient Client()
    {
        var key = Backend.Key;
        lock (_gate)
        {
            if (_client is not null && _clientKey == key) return _client;
            _client = new AnthropicClient { ApiKey = key };
            _clientKey = key;
            return _client;
        }
    }
}
