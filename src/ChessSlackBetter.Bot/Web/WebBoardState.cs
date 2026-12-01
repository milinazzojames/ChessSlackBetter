using ChessSlackBetter.Bot.Games;
using ChessSlackBetter.Bot.Slack;
using ChessSlackBetter.Bot.Users;
using ChessSlackBetter.Chess;
using Microsoft.Extensions.Caching.Memory;

namespace ChessSlackBetter.Bot.Web;

/// <summary>One step of the game for the web board: the position after a turn (or the start, with no SAN).</summary>
/// <param name="Highlight">Squares to highlight: the move's from and to, or the squares a gamble or rule changed.</param>
public sealed record WebPly(string Fen, string? San, IReadOnlyList<string> Highlight, bool Check);

/// <summary>Everything the web board page shows. Moves are offered only to the player to move, on their own link.</summary>
/// <param name="Version">Changes whenever the game does; the page polls with it and gets 204 while nothing's new.</param>
/// <param name="You">"white" or "black" for a player's link, null for a watch-only one.</param>
/// <param name="Dests">Legal moves from each square, when it's your turn.</param>
/// <param name="Castles">Extra drag targets for castling ("e1h1" → "e1g1"), so dragging the king either way works.</param>
/// <param name="Promotions">From-to pairs ("e7e8") that need a promotion piece.</param>
public sealed record WebBoardView(
    string Version,
    string Title,
    string White,
    string Black,
    string? You,
    string Status,
    bool Over,
    bool YourTurn,
    string? ThreadUrl,
    string Theme,
    string Pieces,
    IReadOnlyList<WebPly> Plies,
    IReadOnlyDictionary<string, List<string>>? Dests,
    IReadOnlyDictionary<string, string>? Castles,
    IReadOnlyList<string>? Promotions,
    string? Note);

public sealed class WebBoardState(ISlackApi slack, IUserRepository users, IMemoryCache cache)
{
    public static string VersionOf(GameRecord record) => $"{record.UpdatedAt.UtcTicks}.{record.Moves.Count}.{record.State}";

    public async Task<WebBoardView> BuildAsync(GameRecord record, BoardLink link, CancellationToken ct)
    {
        var game = record.LoadGame();
        var white = await slack.GetUserNameAsync(record.WhiteId, ct);
        var black = await slack.GetUserNameAsync(record.BlackId, ct);
        PieceColor? you = link.UserId is { } user && record.IsPlayer(user) ? record.ColorOf(user) : null;
        var style = you is null ? UserPreferences.None : await users.GetPreferencesAsync(link.UserId!, ct);

        var plies = new List<WebPly>(game.History.Count);
        for (var i = 0; i < game.History.Count; i++)
        {
            var position = game.History[i];
            var move = i == 0 ? null : game.Moves[i - 1];
            plies.Add(new WebPly(position.ToFen(), move is null ? null : Describe(move), Highlights(move), position.IsInCheck()));
        }

        var yourTurn = record.State == GameState.Active && !game.IsOver && you == game.Current.SideToMove;
        string Name(PieceColor color) => color == PieceColor.White ? white : black;

        var status = record.State switch
        {
            GameState.Challenged => $"Waiting for {await slack.GetUserNameAsync(record.OpponentId, ct)} to accept the challenge",
            GameState.Declined => "The challenge was declined",
            GameState.Finished => ResultText(game, Name),
            _ => (yourTurn ? "Your move" : $"{Name(game.Current.SideToMove)} to move") + (game.Current.IsInCheck() ? " — check!" : ""),
        };

        string? note = null;
        if (yourTurn && record.Dice.RiddleFor(link.UserId!) is not null)
        {
            note = "Answer the question in the Slack thread before you move.";
        }
        else if (record.Mode == GameMode.DiceRoll && record.State == GameState.Active)
        {
            note = "Gambles are made in the Slack thread: @ChessBetterBot roll <what you want>, if I fail <penalty>.";
        }

        var (dests, castles, promotions) = yourTurn ? LegalMoves(game.Current) : (null, null, null);
        return new WebBoardView(
            VersionOf(record),
            Messages.ModeName(record.Mode) + (record.Chess960Number is { } n ? $" #{n}" : ""),
            white,
            black,
            you?.ToString().ToLowerInvariant(),
            status,
            record.State is GameState.Finished or GameState.Declined,
            yourTurn,
            await ThreadUrlAsync(record, ct),
            Rendering.BoardTheme.Find(style.Theme)?.Name ?? Rendering.BoardTheme.Default.Name,
            Rendering.PieceSet.Find(style.Pieces)?.Name ?? Rendering.PieceSet.Default.Name,
            plies,
            dests,
            castles,
            promotions,
            note);
    }

    private static string Describe(PlayedMove move) =>
        (move.IsDiceRoll ? "🎲" : move.San) + (move.After is { Count: > 0 } ? " ✦" : "");

    private static List<string> Highlights(PlayedMove? move)
    {
        if (move is null)
        {
            return [];
        }

        var squares = move.IsDiceRoll
            ? move.Edits!.Select(e => e.Square).ToList()
            : [move.Move.From, move.Move.To];
        squares.AddRange((move.After ?? []).Select(e => e.Square));
        return squares.Distinct().Select(Square.Name).ToList();
    }

    private static string ResultText(Game game, Func<PieceColor, string> name)
    {
        string? winner = game.Outcome switch
        {
            GameOutcome.WhiteWins => name(PieceColor.White),
            GameOutcome.BlackWins => name(PieceColor.Black),
            _ => null,
        };
        string? loser = game.Outcome switch
        {
            GameOutcome.WhiteWins => name(PieceColor.Black),
            GameOutcome.BlackWins => name(PieceColor.White),
            _ => null,
        };

        var text = game.Termination switch
        {
            Termination.Checkmate => $"Checkmate — {winner} wins",
            Termination.Resignation => $"{loser} resigned — {winner} wins",
            Termination.Stalemate => "Stalemate — it's a draw",
            Termination.DrawAgreement => "Draw agreed",
            Termination.ThreefoldRepetition => "Draw by threefold repetition",
            Termination.FiftyMoveRule => "Draw by the fifty-move rule",
            Termination.InsufficientMaterial => "Draw — insufficient material",
            Termination.Abandoned => "Game aborted",
            _ => "Game over",
        };
        return game.Termination == Termination.Abandoned ? text : $"{text} ({game.ResultString})";
    }

    /// <summary>
    /// Legal moves as the board needs them. Castling can be dragged both ways: onto the rook (how Chess960 stores
    /// it) and to the king's destination (how normal chess stores it), unless that square is a plain king move too.
    /// </summary>
    public static (Dictionary<string, List<string>>, Dictionary<string, string>, List<string>) LegalMoves(Position position)
    {
        var dests = new Dictionary<string, List<string>>();
        var castles = new Dictionary<string, string>();
        var promotions = new HashSet<string>();
        var legal = position.GenerateLegalMoves();

        void Add(int from, int to)
        {
            var key = Square.Name(from);
            if (!dests.TryGetValue(key, out var list))
            {
                dests[key] = list = [];
            }

            if (!list.Contains(Square.Name(to)))
            {
                list.Add(Square.Name(to));
            }
        }

        foreach (var move in legal)
        {
            Add(move.From, move.To);
            if (move.Promotion != PieceType.None)
            {
                promotions.Add(Square.Name(move.From) + Square.Name(move.To));
            }

            if (position.IsCastling(move, out var kingSide))
            {
                var rank = Square.Rank(move.From);
                var alias = position.Layout.IsStandard
                    ? Square.At(kingSide ? position.Layout.KingRookFile : position.Layout.QueenRookFile, rank)
                    : Square.At(kingSide ? 6 : 2, rank);
                if (alias != move.To && !legal.Any(m => m.From == move.From && m.To == alias))
                {
                    Add(move.From, alias);
                    castles[Square.Name(move.From) + Square.Name(alias)] = move.ToUci();
                }
            }
        }

        return (dests, castles, promotions.ToList());
    }

    private async Task<string?> ThreadUrlAsync(GameRecord record, CancellationToken ct) =>
        await cache.GetOrCreateAsync($"permalink:{record.ChannelId}:{record.ThreadTs}", entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(12);
            return slack.GetPermalinkAsync(record.ChannelId, record.ThreadTs, ct);
        });
}
