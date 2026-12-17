using ChessSlackBetter.Bot.Games;
using ChessSlackBetter.Bot.Quotes;
using ChessSlackBetter.Bot.Users;
using ChessSlackBetter.Chess;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ChessSlackBetter.Bot.Tests;

public class ChessBotServiceTests
{
    private const string Channel = "C1";
    private const string Alice = "UALICE";
    private const string Bob = "UBOB";
    private const string Carol = "UCAROL";

    private readonly FakeSlackApi _slack = new();
    private readonly InMemoryGameRepository _games = new();
    private readonly InMemoryUserRepository _users = new();
    private readonly FakeAnalysisLinks _analysis = new();
    private readonly FakePhilosopher _philosopher = new();
    private readonly ChessBotService _bot;
    private int _ts = 1;

    public ChessBotServiceTests()
    {
        var options = Options.Create(new ChessBotOptions { PublicBaseUrl = "https://chess.example.com" });
        _bot = new ChessBotService(_slack, _games, _users, new InMemoryThreePlayerRepository(), _analysis, new FakeDiceJudge(), new FakeDiceRoller(), _philosopher, options, TimeProvider.System, NullLogger<ChessBotService>.Instance);
    }

    [Fact]
    public async Task Challenge_posts_a_card_with_its_own_thread()
    {
        await Mention(Alice, $"challenge <@{Bob}> white");

        var card = Assert.Single(_slack.Posted);
        Assert.Null(card.ThreadTs);
        Assert.Contains($"<@{Alice}> has challenged <@{Bob}>", card.Text);

        var record = await _games.GetAsync(Channel, "1000.000100");
        Assert.NotNull(record);
        Assert.Equal(GameState.Challenged, record.State);
        Assert.Equal(Alice, record.WhiteId);
        Assert.Equal(Bob, record.BlackId);
    }

    [Fact]
    public async Task Cannot_challenge_yourself_or_the_bot()
    {
        await Mention(Alice, $"challenge <@{Alice}>");
        await Mention(Alice, $"challenge <@{FakeSlackApi.BotId}>");
        Assert.Empty(_slack.Posted);
        Assert.Equal(2, _slack.Replies.Count);
    }

    [Fact]
    public async Task Only_the_challenged_player_can_accept()
    {
        var thread = await StartChallenge();
        await Click(Carol, ActionIds.Accept, thread);
        await Click(Alice, ActionIds.Accept, thread);
        Assert.Equal(GameState.Challenged, (await _games.GetAsync(Channel, thread))!.State);
        Assert.Equal(2, _slack.Replies.Count);

        await Click(Bob, ActionIds.Accept, thread);
        Assert.Equal(GameState.Active, (await _games.GetAsync(Channel, thread))!.State);
        Assert.Contains("game in progress", _slack.Updated.Single().Text);

        var board = _slack.Posted[^1];
        Assert.Equal(thread, board.ThreadTs);
        Assert.Contains($"<@{Alice}>, it's your move (white)", board.Text);
        Assert.Contains("board.png?fen=", board.Blocks!.ToJsonString());
    }

    [Fact]
    public async Task Board_uses_the_preferences_of_the_player_to_move()
    {
        await Mention(Bob, "theme Blue");
        await Mention(Bob, "pieces fantasy");
        Assert.Equal(new UserPreferences("blue", "fantasy"), _users.Preferences[Bob]);
        await Mention(Bob, "theme plaid");
        Assert.Contains("no `plaid` board theme", _slack.Replies[^1].Text);
        await Mention(Bob, "pieces");
        Assert.Contains("Your piece set is *fantasy*", _slack.Replies[^1].Text);

        var thread = await StartChallenge();
        await Click(Bob, ActionIds.Accept, thread);
        Assert.DoesNotContain("theme=", _slack.Posted[^1].Blocks!.ToJsonString());

        await Mention(Alice, "e4", thread);
        var url = _slack.Posted[^1].Blocks!.ToJsonString();
        Assert.Contains("theme=blue", url);
        Assert.Contains("pieces=fantasy", url);
    }

    [Fact]
    public async Task Declining_closes_the_challenge()
    {
        var thread = await StartChallenge();
        await Mention(Bob, "decline", thread);
        Assert.Equal(GameState.Declined, (await _games.GetAsync(Channel, thread))!.State);
        Assert.Contains("declined", _slack.Updated.Single().Text);
    }

    [Fact]
    public async Task Players_move_in_turn_with_or_without_a_mention()
    {
        var thread = await StartGame();

        await Mention(Alice, "e2e4", thread);
        await Say(Bob, "e5", thread);
        await Say(Bob, "Nc6", thread);
        await Say(Alice, "nice", thread);
        await Say(Carol, "Nf3", thread);

        var record = (await _games.GetAsync(Channel, thread))!;
        Assert.Equal(["e2e4", "e7e5"], record.Moves);
        Assert.Contains(_slack.Replies, e => e.User == Bob && e.Text.Contains("not your turn"));
        Assert.Contains("Last move: `1... e5`", _slack.Posted[^1].Blocks![0]!["text"]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task Illegal_moves_are_rejected_privately()
    {
        var thread = await StartGame();
        var posted = _slack.Posted.Count;

        await Mention(Alice, "e2e5", thread);

        Assert.Equal(posted, _slack.Posted.Count);
        var error = Assert.Single(_slack.Replies);
        Assert.Equal(Alice, error.User);
        Assert.Contains("isn't a legal move", error.Text);
    }

    [Fact]
    public async Task Checkmate_finishes_the_game_and_broadcasts_the_result()
    {
        var thread = await StartGame();
        foreach (var (player, move) in new[] { (Alice, "f3"), (Bob, "e5"), (Alice, "g4"), (Bob, "Qh4#") })
        {
            await Say(player, move, thread);
        }

        var record = (await _games.GetAsync(Channel, thread))!;
        Assert.Equal(GameState.Finished, record.State);
        Assert.Equal(GameOutcome.BlackWins, record.Outcome);
        Assert.Equal("https://lichess.org/abc123", record.AnalysisUrl);

        var gameOver = _slack.Posted[^1];
        Assert.True(gameOver.Broadcast);
        Assert.Contains("Checkmate!", gameOver.Text);
        Assert.Contains("1. f3 e5 2. g4 Qh4#", gameOver.Blocks!.ToJsonString());
        Assert.Contains("[White \\u0022ualice\\u0022]", gameOver.Blocks.ToJsonString());
        Assert.Contains("0-1", _slack.Updated[^1].Text);

        await Say(Alice, "e4", thread);
        Assert.Equal(4, (await _games.GetAsync(Channel, thread))!.Moves.Count);
    }

    [Fact]
    public async Task Resign_button_ends_the_game()
    {
        var thread = await StartGame();
        await Click(Alice, ActionIds.Resign, thread);

        var record = (await _games.GetAsync(Channel, thread))!;
        Assert.Equal(GameOutcome.BlackWins, record.Outcome);
        Assert.Equal(Termination.Resignation, record.Termination);
        Assert.Contains($"<@{Alice}> resigned", _slack.Posted[^1].Text);
    }

    [Fact]
    public async Task Draw_needs_both_players()
    {
        var thread = await StartGame();
        await Mention(Alice, "draw", thread);
        Assert.Contains("offers a draw", _slack.Posted[^1].Text);
        Assert.Equal(GameState.Active, (await _games.GetAsync(Channel, thread))!.State);

        await Click(Bob, ActionIds.AcceptDraw, thread);
        var record = (await _games.GetAsync(Channel, thread))!;
        Assert.Equal(GameOutcome.Draw, record.Outcome);
        Assert.Equal(Termination.DrawAgreement, record.Termination);
    }

    [Fact]
    public async Task Draw_offer_can_be_declined_and_is_cleared_by_a_move()
    {
        var thread = await StartGame();
        await Mention(Alice, "draw", thread);
        await Click(Bob, ActionIds.DeclineDraw, thread);
        Assert.Null((await _games.GetAsync(Channel, thread))!.DrawOfferedBy);

        await Mention(Alice, "draw", thread);
        await Say(Alice, "e4", thread);
        Assert.Null((await _games.GetAsync(Channel, thread))!.DrawOfferedBy);
    }

    [Fact]
    public async Task A_quote_can_follow_a_turn()
    {
        var thread = await StartGame();
        await Say(Alice, "e4", thread);
        Assert.Contains("White just played e4", _philosopher.Situations.Single());
        Assert.DoesNotContain(":scroll:", _slack.Posted[^1].Text);

        _philosopher.Next = new Quote("Πάντα ῥεῖ.", "Ancient Greek", "Heraclitus");
        await Say(Bob, "e5", thread);
        var quote = _slack.Posted[^1];
        Assert.Equal(thread, quote.ThreadTs);
        Assert.Equal(":scroll: _Πάντα ῥεῖ._\n> — Heraclitus · _Ancient Greek_", quote.Text);
    }

    [Fact]
    public async Task A_meme_can_follow_a_turn()
    {
        var thread = await StartGame();
        _philosopher.Next = new Meme("https://i.imgur.com/abc.gif", "When the queen goes for a walk", "A cat knocking a queen off a board", "https://imgur.com/abc");
        await Say(Alice, "e4", thread);

        var meme = _slack.Posted[^1];
        Assert.Equal(thread, meme.ThreadTs);
        Assert.Equal(":frame_with_picture: When the queen goes for a walk", meme.Text);
        var image = meme.Blocks![0]!;
        Assert.Equal("image", (string)image["type"]!);
        Assert.Equal("https://i.imgur.com/abc.gif", (string)image["image_url"]!);
        Assert.Equal("A cat knocking a queen off a board", (string)image["alt_text"]!);
        Assert.Equal("<https://imgur.com/abc|source>", (string)meme.Blocks[1]!["elements"]![0]!["text"]!);
    }

    [Fact]
    public async Task A_meme_slack_cant_show_becomes_a_stored_quote()
    {
        var thread = await StartGame();
        _slack.Reject = m => m.Blocks?.ToJsonString().Contains("gone.png") == true;
        _philosopher.Next = new Meme("https://example.com/gone.png", "Caption", "Alt", null);
        await Say(Alice, "e4", thread);

        Assert.StartsWith(":scroll:", _slack.Posted[^1].Text);
        Assert.Equal(thread, _slack.Posted[^1].ThreadTs);
    }

    [Fact]
    public void Quotes_are_rare_and_fall_back_to_stored_ones_without_an_api_key()
    {
        var memes = new FakeMemeFinder { Next = new Meme("https://i.imgur.com/abc.gif", "c", "a", null) };
        Musing? Ask(double chance) => new Philosopher(
                Options.Create(new ChessBotOptions { QuoteChance = chance, MemeShare = 1 }),
                Options.Create(new Dice.AnthropicOptions()),
                memes,
                NullLogger<Philosopher>.Instance)
            .MaybeMuseAsync("Chess. White just played e4.").Result;

        Assert.Null(Ask(0));
        Assert.Contains((Quote)Ask(1)!, Philosopher.Fallback);
        Assert.Empty(memes.Situations); // memes need an API key
        Assert.Equal(0.01, new ChessBotOptions().QuoteChance);
        Assert.Equal(0.5, new ChessBotOptions().MemeShare);
    }

    [Fact]
    public async Task Memes_take_their_share_and_are_searched_for_later()
    {
        var memes = new FakeMemeFinder { Next = new Meme("https://i.imgur.com/abc.gif", "c", "a", null) };
        var philosopher = new Philosopher(
            Options.Create(new ChessBotOptions { QuoteChance = 1, MemeShare = 1 }),
            Options.Create(new Dice.AnthropicOptions { ApiKey = "sk-ant-test" }),
            memes,
            NullLogger<Philosopher>.Instance);

        var pending = Assert.IsType<PendingMusing>(await philosopher.MaybeMuseAsync("Chess. White just played e4."));
        Assert.Empty(memes.Situations); // nothing searched until the bot asks
        Assert.Same(memes.Next, await pending.FindAsync(CancellationToken.None));
        Assert.Equal("Chess. White just played e4.", memes.Situations.Single());
    }

    [Fact]
    public async Task A_meme_found_later_is_posted_to_the_game_thread()
    {
        var thread = await StartGame();
        var found = new TaskCompletionSource<Musing>();
        _philosopher.Next = new PendingMusing(_ => found.Task);
        await Say(Alice, "e4", thread);
        var board = _slack.Posted[^1];
        Assert.DoesNotContain(":frame_with_picture:", board.Text); // the move didn't wait for the search

        found.SetResult(new Meme("https://i.imgur.com/abc.gif", "Opening with flair", "A chess GIF", null));
        await Task.Yield();
        var meme = _slack.Posted[^1];
        Assert.Equal(":frame_with_picture: Opening with flair", meme.Text);
        Assert.Equal(thread, meme.ThreadTs);
    }

    [Fact]
    public async Task Each_player_can_undo_their_last_move_once()
    {
        var thread = await StartGame();
        await Mention(Alice, "undo", thread);
        Assert.Contains("only undo your last move", _slack.Replies[^1].Text);

        await Say(Alice, "e4", thread);
        await Mention(Bob, "undo", thread);
        Assert.Contains("only undo your last move", _slack.Replies[^1].Text);

        await Mention(Alice, "undo", thread);
        Assert.Contains($"<@{Alice}> took back *e4*", _slack.Posted[^2].Text);
        Assert.Empty((await _games.GetAsync(Channel, thread))!.Moves);

        await Say(Alice, "d4", thread);
        await Mention(Alice, "undo", thread);
        Assert.Contains("already used your undo", _slack.Replies[^1].Text);

        // Bob still has an undo of their own, and the game carries on from the right position.
        await Say(Bob, "d5", thread);
        await Mention(Bob, "takeback", thread);
        await Say(Bob, "Nf6", thread);
        var record = (await _games.GetAsync(Channel, thread))!;
        Assert.Equal(["d2d4", "g8f6"], record.Moves);
        Assert.Equal([Alice, Bob], record.UndosUsedBy);
    }

    [Fact]
    public async Task Undo_is_only_for_normal_chess()
    {
        await Mention(Alice, $"chess960 <@{Bob}> white");
        var thread = (await _games.GetOpenGamesAsync(Bob)).Single().ThreadTs;
        await Click(Bob, ActionIds.Accept, thread);
        await Say(Alice, "g3", thread);
        await Mention(Alice, "undo", thread);
        Assert.Contains("only allowed in normal chess", _slack.Replies[^1].Text);
    }

    [Fact]
    public async Task Abort_only_before_both_players_move_and_does_not_count()
    {
        var thread = await StartGame();
        await Say(Alice, "e4", thread);
        await Mention(Bob, "abort", thread);
        Assert.Equal(Termination.Abandoned, (await _games.GetAsync(Channel, thread))!.Termination);
        Assert.Empty(_analysis.Imported);

        var second = await StartGame();
        await Say(Alice, "e4", second);
        await Say(Bob, "e5", second);
        await Mention(Bob, "abort", second);
        Assert.Equal(GameState.Active, (await _games.GetAsync(Channel, second))!.State);

        await Mention(Alice, "stats");
        Assert.Contains("hasn't finished any games", _slack.Posted[^1].Text);
    }

    [Fact]
    public async Task Stats_and_leaderboard_count_results()
    {
        var first = await StartGame();
        await Click(Bob, ActionIds.Resign, first);
        var second = await StartGame();
        await Mention(Alice, "draw", second);
        await Mention(Bob, "draw", second);

        await Mention(Carol, $"stats <@{Alice}>");
        Assert.Contains("*1* wins, *0* losses, *1* draws (2 games)", _slack.Posted[^1].Text);

        await Mention(Carol, "leaderboard");
        var board = _slack.Posted[^1].Text;
        Assert.True(board.IndexOf(Alice, StringComparison.Ordinal) < board.IndexOf(Bob, StringComparison.Ordinal));
        Assert.Contains("*1.5* pts", board);
        Assert.Contains(":white_circle: White 1W 0L 1D · :black_circle: Black 0W 0L 0D", board);
        Assert.Contains(":white_circle: White 0W 0L 0D · :black_circle: Black 0W 1L 1D", board);
    }

    [Fact]
    public async Task Games_lists_open_games_with_links()
    {
        await StartGame();
        await Mention(Alice, "games");
        var reply = _slack.Replies[^1].Text;
        Assert.Contains($"vs <@{Bob}>", reply);
        Assert.Contains("*your move*", reply);
        Assert.Contains("https://example.slack.com/archives/", reply);
    }

    [Fact]
    public async Task Game_commands_outside_a_game_thread_get_a_hint()
    {
        await Mention(Alice, "e4");
        Assert.Contains("no game in this thread", _slack.Replies.Single().Text);
    }

    [Fact]
    public async Task Text_boards_are_used_without_a_public_url()
    {
        var bot = new ChessBotService(_slack, _games, _users, new InMemoryThreePlayerRepository(), _analysis, new FakeDiceJudge(), new FakeDiceRoller(), new FakePhilosopher(), Options.Create(new ChessBotOptions()), TimeProvider.System, NullLogger<ChessBotService>.Instance);
        await bot.HandleMessageAsync(new(Channel, Alice, $"<@{FakeSlackApi.BotId}> challenge <@{Bob}> white", NextTs(), null, true));
        var thread = "1000.000100";
        await bot.HandleActionAsync(new(ActionIds.Accept, Bob, Channel, thread));

        var blocks = _slack.Posted[^1].Blocks!.ToJsonString();
        Assert.DoesNotContain("board.png", blocks);
        Assert.Contains("r n b q k b n r", blocks);
    }

    private async Task<string> StartChallenge()
    {
        await Mention(Alice, $"challenge <@{Bob}> white");
        var record = (await _games.GetOpenGamesAsync(Bob)).Single(g => g.State == GameState.Challenged);
        return record.ThreadTs;
    }

    private async Task<string> StartGame()
    {
        var thread = await StartChallenge();
        await Click(Bob, ActionIds.Accept, thread);
        return thread;
    }

    private Task Mention(string user, string text, string? thread = null) =>
        _bot.HandleMessageAsync(new IncomingMessage(Channel, user, $"<@{FakeSlackApi.BotId}> {text}", NextTs(), thread, IsMention: true));

    private Task Say(string user, string text, string thread) =>
        _bot.HandleMessageAsync(new IncomingMessage(Channel, user, text, NextTs(), thread, IsMention: false));

    private Task Click(string user, string actionId, string thread) =>
        _bot.HandleActionAsync(new IncomingAction(actionId, user, Channel, thread));

    private string NextTs() => $"{_ts++}.000001";
}
