using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using ChessSlackBetter.Bot.Games;
using ChessSlackBetter.Bot.Rendering;
using ChessSlackBetter.Bot.Slack;
using Microsoft.Extensions.Options;
using SkiaSharp;

namespace ChessSlackBetter.Bot.Web;

public sealed record WebMoveRequest(string Uci, int Ply);

/// <summary>Result of a move from the web board: an error to show, or the position after the move.</summary>
public sealed record WebMoveResult(string? Error, string? Fen);

/// <summary>
/// The web board: a drag-and-drop page for a two-player game at <c>/play/{token}</c> (see <see cref="BoardLinks"/>),
/// its state as JSON, and moves posted back from it. Moves go through the same <see cref="WorkQueue"/> as Slack
/// messages, so they can't race a move typed in the thread, and the thread gets the new board as usual.
/// </summary>
public static partial class WebBoardEndpoints
{
    public static void MapWebBoardEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/play/{token}", PageAsync);
        app.MapGet("/play/{token}/state", StateAsync);
        app.MapPost("/play/{token}/move", MoveAsync);
        app.MapGet("/web/board.css", Css);
        app.MapGet("/web/pieces/{set}/{file}", Piece);
    }

    private static async Task<IResult> PageAsync(string token, HttpResponse response, IOptions<ChessBotOptions> options)
    {
        NoStore(response);
        if (BoardLinks.Read(options.Value.LinkSecret, token) is null)
        {
            return Results.NotFound("This board link isn't valid. Ask the bot for a new one with the Open board button.");
        }

        await using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("ChessSlackBetter.Bot.Web.board.html")!;
        using var reader = new StreamReader(stream);
        return Results.Content(await reader.ReadToEndAsync(), "text/html; charset=utf-8");
    }

    private static async Task<IResult> StateAsync(
        string token,
        string? v,
        HttpResponse response,
        IOptions<ChessBotOptions> options,
        IGameRepository games,
        WebBoardState state,
        CancellationToken ct)
    {
        NoStore(response);
        if (BoardLinks.Read(options.Value.LinkSecret, token) is not { } link ||
            await games.GetAsync(link.ChannelId, link.ThreadTs, ct) is not { } record)
        {
            return Results.NotFound();
        }

        if (v == WebBoardState.VersionOf(record))
        {
            return Results.NoContent();
        }

        return Results.Json(await state.BuildAsync(record, link, ct));
    }

    private static async Task<IResult> MoveAsync(
        string token,
        WebMoveRequest request,
        HttpResponse response,
        IOptions<ChessBotOptions> options,
        WorkQueue queue,
        CancellationToken ct)
    {
        NoStore(response);
        if (BoardLinks.Read(options.Value.LinkSecret, token) is not { UserId: { } userId } link)
        {
            return Results.Json(new WebMoveResult("This link can only watch the game.", null), statusCode: StatusCodes.Status403Forbidden);
        }

        if (!Uci().IsMatch(request.Uci ?? ""))
        {
            return Results.Json(new WebMoveResult("That isn't a move.", null), statusCode: StatusCodes.Status400BadRequest);
        }

        // The queue runs the move; the bot answers as soon as it has accepted or refused it, then carries on posting
        // the board (and anything dice rules do) to Slack.
        var result = new TaskCompletionSource<WebMoveResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.Enqueue(async (services, queueCt) =>
        {
            try
            {
                await services.GetRequiredService<ChessBotService>()
                    .WebMoveAsync(link.ChannelId, link.ThreadTs, userId, request.Uci!, request.Ply, r => result.TrySetResult(r), queueCt);
            }
            finally
            {
                result.TrySetResult(new WebMoveResult("Something went wrong making that move. Try again.", null));
            }
        });

        try
        {
            return Results.Json(await result.Task.WaitAsync(TimeSpan.FromSeconds(30), ct));
        }
        catch (TimeoutException)
        {
            return Results.Json(new WebMoveResult("The bot is busy. Your move may still go through, so check the board in a moment.", null),
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    /// <summary>The player's board colours and pieces, in chessground's CSS classes.</summary>
    private static IResult Css(string? theme, string? pieces, HttpResponse response)
    {
        var colours = BoardTheme.Find(theme) ?? BoardTheme.Default;
        var set = PieceSet.Find(pieces) ?? PieceSet.Default;

        var svg = new StringBuilder($"<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 8 8' shape-rendering='crispEdges'><rect width='8' height='8' fill='{Hex(colours.Light)}'/>");
        for (var y = 0; y < 8; y++)
        {
            for (var x = 0; x < 8; x++)
            {
                if ((x + y) % 2 == 1)
                {
                    svg.Append($"<rect x='{x}' y='{y}' width='1' height='1' fill='{Hex(colours.Dark)}'/>");
                }
            }
        }

        svg.Append("</svg>");
        var highlight = colours.Highlight ?? new SKColor(155, 199, 0);
        var css = new StringBuilder();
        css.AppendLine($"cg-board {{ background-color: {Hex(colours.Light)}; background-image: url('data:image/svg+xml;base64,{Convert.ToBase64String(Encoding.UTF8.GetBytes(svg.ToString()))}'); }}");
        css.AppendLine($"cg-board square.last-move {{ background-color: rgba({highlight.Red}, {highlight.Green}, {highlight.Blue}, 0.41); }}");
        foreach (var (role, letter) in new[] { ("pawn", "P"), ("knight", "N"), ("bishop", "B"), ("rook", "R"), ("queen", "Q"), ("king", "K") })
        {
            css.AppendLine($".cg-wrap piece.{role}.white {{ background-image: url('pieces/{set.Name}/w{letter}.svg'); }}");
            css.AppendLine($".cg-wrap piece.{role}.black {{ background-image: url('pieces/{set.Name}/b{letter}.svg'); }}");
        }

        response.Headers.CacheControl = "public, max-age=86400";
        return Results.Text(css.ToString(), "text/css");
    }

    private static IResult Piece(string set, string file, HttpResponse response)
    {
        if (PieceSet.Find(set) is not { } pieces || !PieceFile().IsMatch(file) ||
            Assembly.GetExecutingAssembly().GetManifestResourceStream($"ChessSlackBetter.Bot.Rendering.Pieces.{pieces.Name}.{file}") is not { } stream)
        {
            return Results.NotFound();
        }

        response.Headers.CacheControl = "public, max-age=31536000, immutable";
        return Results.Stream(stream, "image/svg+xml");
    }

    private static void NoStore(HttpResponse response)
    {
        // The token in the URL is the player's key, so keep it out of caches, referrers and search engines.
        response.Headers.CacheControl = "no-store";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers["X-Robots-Tag"] = "noindex";
    }

    private static string Hex(SKColor c) => $"#{c.Red:x2}{c.Green:x2}{c.Blue:x2}";

    [GeneratedRegex("^[a-h][1-8][a-h][1-8][qrbn]?$")]
    private static partial Regex Uci();

    [GeneratedRegex("^[wb][PNBRQK]\\.svg$")]
    private static partial Regex PieceFile();
}
