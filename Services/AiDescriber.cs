using System.Text.Json;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Beta.Messages;

namespace SimplePhoto.Services;

/// <summary>Asks Claude (paid Claude API) to describe one photo and returns a title, description and keywords.</summary>
public sealed class AiDescriber : IPhotoDescriber
{
    readonly AnthropicClient _client;
    readonly string _model;


    public AiDescriber(string apiKey, string model)
    {
        _client = new AnthropicClient { ApiKey = apiKey, MaxRetries = 4, Timeout = TimeSpan.FromMinutes(3) };
        _model = model;
    }

    public async Task<PhotoDescription> DescribeAsync(byte[] jpegBytes, string folderHint, string fileName,
        DateTime? takenDate, CancellationToken ct, string? videoNote = null)
    {
        var context = DescriptionPrompt.UserText(folderHint, fileName, takenDate, videoNote);

        var parameters = new MessageCreateParams
        {
            Model = _model,
            MaxTokens = 4000,
            System = DescriptionPrompt.System,
            OutputConfig = new BetaOutputConfig
            {
                Effort = Effort.Low,
                Format = new BetaJsonOutputFormat
                {
                    Schema = DescriptionPrompt.Schema(),
                },
            },
            Messages =
            [
                new BetaUserMessageParam
                {
                    Content = new List<BetaContentBlockParam>
                    {
                        new BetaImageBlockParam
                        {
                            Source = new BetaBase64ImageSource
                            {
                                Data = Convert.ToBase64String(jpegBytes),
                                MediaType = MediaType.ImageJpeg,
                            },
                        },
                        new BetaTextBlockParam { Text = context },
                    },
                },
            ],
        };

        // If Claude declines a photo for safety reasons, the API can retry it on a suitable model
        // in the same request. Supported on Opus 5.5 and Sonnet 5.5 (not Haiku).
        if (_model is "claude-opus-5-5" or "claude-sonnet-5-5")
        {
            parameters = parameters with
            {
                Betas = ["server-side-fallback-2026-07-01"],
                Fallbacks = new Default(),
            };
        }

        BetaMessage response;
        try
        {
            response = await _client.Beta.Messages.Create(parameters, ct);
        }
        catch (AnthropicUnauthorizedException ex)
        {
            throw new FatalRunException("Your Claude API key was not accepted. Open Settings and check the key.", ex);
        }
        catch (AnthropicPaymentRequiredException ex)
        {
            throw new FatalRunException("Your Claude API account is out of credit. Add credit in the Claude Console, then run again.", ex);
        }
        catch (AnthropicForbiddenException ex)
        {
            throw new FatalRunException("Your Claude API key does not have permission to use this model. Check Settings.", ex);
        }
        catch (AnthropicNotFoundException ex)
        {
            throw new FatalRunException($"The model \"{_model}\" was not found. Pick another model in Settings.", ex);
        }

        if (response.StopReason == "refusal")
            throw new InvalidOperationException("Claude declined to describe this photo.");
        if (response.StopReason == "max_tokens")
            throw new InvalidOperationException("The description was cut off (response too long).");

        var text = string.Concat(response.Content
            .Select(b => b.TryPickText(out BetaTextBlock? t) ? t.Text : null)
            .Where(t => t != null));
        return DescriptionPrompt.Parse(text);
    }
}
