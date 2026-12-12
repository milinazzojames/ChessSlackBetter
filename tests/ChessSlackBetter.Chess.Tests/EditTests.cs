namespace ChessSlackBetter.Chess.Tests;

public class EditTests
{
    private static SquareEdit[] Edits(params string[] edits) => edits.Select(SquareEdit.Parse).ToArray();

    [Fact]
    public void Edits_replace_a_move_and_pass_the_turn()
    {
        var game = new Game();
        Assert.True(game.TryPlay("e4", out _, out _));
        Assert.True(game.TryPlay("e5", out _, out _));

        Assert.True(game.TryApplyEdits(Edits("e4=B"), out var error), error);

        Assert.Equal(new Piece(PieceType.Bishop, PieceColor.White), game.Current[Square.Parse("e4")]);
        Assert.Equal(PieceColor.Black, game.Current.SideToMove);
        Assert.True(game.LastMove!.IsDiceRoll);
        Assert.Equal("1. e4 e5 2. {dice e4=B}", game.MovesSan());
    }

    [Fact]
    public void History_has_the_position_after_every_turn_including_rule_edits()
    {
        var game = new Game();
        game.TryPlay("e4", out _, out _);
        game.TryApplyEdits(Edits("e4=-"), out _);
        Assert.True(game.TryApplyAfterTurn(Edits("a3=P"), out var error), error);

        Assert.Equal(3, game.History.Count);
        Assert.Equal(Position.StartFen, game.History[0].ToFen());
        Assert.Equal(PieceType.Pawn, game.History[1][Square.Parse("e4")].Type);
        Assert.Equal(game.Current, game.History[2]);
        Assert.True(game.History[2][Square.Parse("a3")].Type == PieceType.Pawn && game.History[2][Square.Parse("e4")].IsEmpty);
        Assert.Equal(game.Current.ToFen(), Game.Replay(game.Moves.Select(m => m.ToToken())).History[^1].ToFen());
    }

    [Fact]
    public void Dice_games_replay_from_tokens()
    {
        var game = new Game();
        game.TryPlay("e4", out _, out _);
        game.TryPlay("d5", out _, out _);
        game.TryApplyEdits(Edits("e4=-", "d5=-"), out _);
        game.TryPlay("Nf6", out _, out _);

        var tokens = game.Moves.Select(m => m.ToToken()).ToList();
        Assert.Equal(["e2e4", "d7d5", "dice:e4=-,d5=-", "g8f6"], tokens);
        Assert.Equal(game.Current.ToFen(), Game.Replay(tokens).Current.ToFen());
    }

    [Fact]
    public void Removing_a_rook_drops_its_castling_right()
    {
        var position = Position.Start.WithEdits(Edits("h1=-"));
        Assert.Equal(CastlingRights.WhiteQueenSide | CastlingRights.BlackKingSide | CastlingRights.BlackQueenSide, position.Castling);
    }

    [Theory]
    [InlineData("e1=-", "Kings")]
    [InlineData("e4=K", "Kings")]
    [InlineData("a8=P", "Pawns")]
    public void Rejects_illegal_edits(string edit, string expectedError)
    {
        Assert.False(Game.ValidateEdits(Position.Start, Edits(edit), out var error));
        Assert.Contains(expectedError, error);
    }

    [Theory]
    [InlineData("rnbqkbnr/ppp1pppp/8/8/8/8/PPPPPPPP/RNBQKBNR w KQkq - 0 1", "d8=p", "d8d7")]
    [InlineData("rnbqkbnr/pppppppp/8/8/8/8/PPP1PPPP/RNBQKBNR b KQkq - 0 1", "d1=P", "d1d2")]
    public void Pawns_on_their_own_back_rank_are_allowed_and_can_move(string fen, string edit, string expectedMove)
    {
        // A player's gamble turns the opponent's queen into a pawn; the opponent can then push it.
        var start = Position.FromFen(fen);
        Assert.True(Game.ValidateEdits(start, Edits(edit), out var error), error);

        var after = start.WithEdits(Edits(edit));
        Assert.Contains(after.GenerateLegalMoves(), m => m.ToUci() == expectedMove);
    }

    [Fact]
    public void Rejects_edits_that_leave_your_king_in_check()
    {
        // Removing the f2 pawn exposes the white king to the queen on h4.
        var position = Position.FromFen("rnb1kbnr/pppp1ppp/8/4p3/7q/8/PPPPPPPP/RNBQKBNR w KQkq - 0 1");
        Assert.False(Game.ValidateEdits(position, Edits("f2=-"), out var error));
        Assert.Contains("your own king in check", error);
    }

    [Fact]
    public void Empty_edits_just_pass_the_turn_and_replay()
    {
        var game = new Game();
        game.TryPlay("e4", out _, out _);

        Assert.True(game.TryApplyEdits([], out var error), error);
        Assert.Equal(PieceColor.White, game.Current.SideToMove);
        Assert.Equal("1. e4 {dice}", game.MovesSan());

        var replayed = Game.Replay(game.Moves.Select(m => m.ToToken()));
        Assert.Equal(game.Current.ToFen(), replayed.Current.ToFen());
    }

    [Fact]
    public void Finds_forced_mates()
    {
        // Black's only move is Kh7, then Qh1 is mate. With White to move, Qg7 mates at once.
        var blackToMove = Position.FromFen("7k/5K2/8/8/8/8/8/6Q1 b - - 0 1");
        Assert.True(blackToMove.IsMatedWithin(1));
        Assert.True(Position.FromFen("7k/5K2/8/8/8/8/8/6Q1 w - - 0 1").CanForceMate(1));

        // A lone queen can't mate without its king's help.
        var loneQueen = Position.FromFen("7k/8/8/8/8/8/8/K5Q1 b - - 0 1");
        Assert.False(loneQueen.IsMatedWithin(2));
        Assert.False(Position.Start.CanForceMate(2));
    }

    [Fact]
    public void Rejects_checkmate_by_dice()
    {
        // A white rook appearing on a8 would mate the boxed-in black king.
        var position = Position.FromFen("6k1/5ppp/8/8/8/8/8/6K1 w - - 0 1");
        Assert.False(Game.ValidateEdits(position, Edits("a8=R"), out var error));
        Assert.Contains("checkmate", error);
    }
}
