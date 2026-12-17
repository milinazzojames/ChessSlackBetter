using System.Text.Json;
using Anthropic;
using Anthropic.Models.Beta.Messages;
using ChessSlackBetter.Bot.Dice;
using Microsoft.Extensions.Options;

namespace ChessSlackBetter.Bot.Quotes;

/// <summary>A picture or GIF found on the web, checked to be a real image Slack can show.</summary>
public sealed record Meme(string ImageUrl, string Caption, string AltText, string? SourceUrl) : Musing;

public interface IMemeFinder
{
    /// <summary>Finds a chess meme, GIF or picture that loosely fits <paramref name="situation"/>; null if none turns up.</summary>
    Task<Meme?> FindAsync(string situation, CancellationToken ct = default);
}

/// <summary>
/// Asks Claude to search the web for a fitting image. Claude only suggests URLs: code downloads each one and keeps
/// the first that really is a PNG, JPEG or GIF, since Slack drops the whole message if an image won't load.
/// </summary>
public sealed class MemeFinder(
    HttpClient http,
    IOptions<AnthropicOptions> anthropicOptions,
    ILogger<MemeFinder> logger) : IMemeFinder
{
    private const long MaxImageBytes = 10 * 1024 * 1024;

    private static readonly HashSet<string> ImageTypes = ["image/png", "image/jpeg", "image/gif"];

    private const string SystemPrompt = """
        You are the resident meme scout of a chess bot in Slack. Once in a while, after someone's turn, the bot posts
        a picture or GIF instead of a quote. Use web search (and web fetch to read pages) to find one: a chess meme,
        a funny chess GIF, a famous chess photo or painting, or anything else that loosely echoes what is happening
        in the game (a blunder, a lost queen, a king on the run, a long quiet grind, a sacrifice, a game just won).
        A loose fit is fine; a fun pick beats a literal one.

        Rules:
        - Return direct links to the image file itself (ending in .png, .jpg, .jpeg or .gif, or a URL that serves the
          image bytes directly), not to a web page that contains it. Good sources include i.imgur.com,
          i.redd.it, upload.wikimedia.org and media.giphy.com.
        - Only use URLs you actually saw in search results or fetched pages. Never invent or guess a URL.
        - Keep it safe for work: no slurs, nudity, gore or politics.
        - Give up to five candidates, best first; code checks each and uses the first that loads.
        - The caption is one short, witty line for the chat, tying the image to the game. Don't name squares or moves.
        """;

    private static readonly Dictionary<string, JsonElement> Schema = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""
        {
          "type": "object",
          "properties": {
            "candidates": {
              "type": "array",
              "items": {
                "type": "object",
                "properties": {
                  "imageUrl": { "type": "string", "description": "Direct URL of the image file" },
                  "sourceUrl": { "type": "string", "description": "Page the image was found on" },
                  "altText": { "type": "string", "description": "Short description of the image, for screen readers" }
                },
                "required": ["imageUrl", "sourceUrl", "altText"],
                "additionalProperties": false
              }
            },
            "caption": { "type": "string", "description": "One short line to post with the image" }
          },
          "required": ["candidates", "caption"],
          "additionalProperties": false
        }
        """)!;

    public async Task<Meme?> FindAsync(string situation, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(anthropicOptions.Value.ApiKey))
        {
            return null;
        }

        try
        {
            var found = await AskAsync(situation, ct);
            if (found is null || string.IsNullOrWhiteSpace(found.Caption))
            {
                return null;
            }

            foreach (var candidate in found.Candidates.Take(5))
            {
                if (await ResolveImageAsync(candidate.ImageUrl, ct) is { } imageUrl)
                {
                    var alt = string.IsNullOrWhiteSpace(candidate.AltText) ? "A chess meme" : candidate.AltText.Trim();
                    var source = Uri.TryCreate(candidate.SourceUrl, UriKind.Absolute, out var s) && s.Scheme == Uri.UriSchemeHttps ? s.AbsoluteUri : null;
                    return new Meme(imageUrl, found.Caption.Trim(), Truncate(alt, 2000), source);
                }
            }

            logger.LogInformation("None of Claude's {Count} meme candidates loaded as an image", found.Candidates.Count);
            return null;
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(e, "Couldn't find a meme with Claude; posting a quote instead");
            return null;
        }
    }

    private async Task<MemeDto?> AskAsync(string situation, CancellationToken ct)
    {
        var client = new AnthropicClient { ApiKey = anthropicOptions.Value.ApiKey };
        var response = await client.Beta.Messages.Create(new MessageCreateParams
        {
            Model = anthropicOptions.Value.Model,
            MaxTokens = 16000,
            Betas = ["server-side-fallback-2026-07-01"],
            Fallbacks = new Default(),
            System = SystemPrompt,
            Tools =
            [
                new BetaToolUnion(new BetaWebSearchTool20260209 { MaxUses = 4 }),
                new BetaToolUnion(new BetaWebFetchTool20260209 { MaxUses = 4 }),
            ],
            OutputConfig = new BetaOutputConfig
            {
                Effort = Effort.Low,
                Format = new BetaJsonOutputFormat { Schema = Schema },
            },
            Messages = [new BetaUserMessageParam { Content = $"The game: {situation}" }],
        }, ct);

        // A paused turn (pause_turn) means the search ran long; the bot just posts a quote this time.
        if (response.StopReason != "end_turn")
        {
            logger.LogInformation("Meme search stopped early ({StopReason})", response.StopReason);
            return null;
        }

        var json = string.Concat(response.Content.Select(b => b.Value).OfType<BetaTextBlock>().Select(t => t.Text));
        logger.LogDebug("Meme search answered {Json}", json);
        return JsonSerializer.Deserialize<MemeDto>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }

    /// <summary>
    /// Downloads the start of the URL to check it's an image Slack can show, and returns where it ends up after
    /// redirects (so Slack doesn't have to follow them); null if it isn't one.
    /// </summary>
    private async Task<string?> ResolveImageAsync(string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || url.Length > 3000)
        {
            return null;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("ChessSlackBetter/1.0");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            var type = response.Content.Headers.ContentType?.MediaType;
            var length = response.Content.Headers.ContentLength;
            var final = response.RequestMessage?.RequestUri ?? uri;
            return response.IsSuccessStatusCode &&
                   type is not null && ImageTypes.Contains(type) &&
                   length is null or (> 0 and <= MaxImageBytes) &&
                   final.Scheme == Uri.UriSchemeHttps && final.AbsoluteUri.Length <= 3000
                ? final.AbsoluteUri
                : null;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max];

    private sealed record MemeDto(List<CandidateDto> Candidates, string Caption);

    private sealed record CandidateDto(string ImageUrl, string SourceUrl, string AltText);
}
