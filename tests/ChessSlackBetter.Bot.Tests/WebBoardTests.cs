using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using ChessSlackBetter.Bot.Games;
using ChessSlackBetter.Bot.Slack;
using ChessSlackBetter.Bot.Web;
using ChessSlackBetter.Chess;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace ChessSlackBetter.Bot.Tests;

public sealed class WebBoardTests : IClassFixture<WebBoardTests.Factory>
{
    private const string Secret = "test-signing-secret";
    private const string Channel = "C1";
    private const string Alice = "UALICE";
    private const string Bob = "UBOB";

    private readonly Factory _factory;

    public WebBoardTests(Factory factory) => _factory = factory;

    [Fact]
    public void Links_round_trip_and_reject_tampering()
    {
        var link = new BoardLink(Channel, "123.456", Alice);
        var token = BoardLinks.Create(Secret, link);

        Assert.Equal(link, BoardLinks.Read(Secret, token));
        Assert.Equal(link with { UserId = null }, BoardLinks.Read(Secret, BoardLinks.Create(Secret, link with { UserId = null })));
        Assert.Null(BoardLinks.Read("other-secret", token));

        var forged = BoardLinks.Create(Secret, link with { UserId = Bob }).Split('.')[0] + "." + token.Split('.')[1];
        Assert.Null(BoardLinks.Read(Secret, forged));
        Assert.Null(BoardLinks.Read(Secret, "nonsense"));
        Assert.Null(BoardLinks.Read(Secret, "!!!.???"));
    }

    [Fact]
    public void Castling_can_be_dragged_onto_the_rook_or_to_the_kings_square()
    {
        var game = Game.Replay(["e2e4", "e7e5", "g1f3", "b8c6", "f1c4", "f8c5"]);
        var (dests, castles, _) = WebBoardState.LegalMoves(game.Current);
        Assert.Contains("g1", dests["e1"]);
        Assert.Contains("h1", dests["e1"]);
        Assert.Equal("e1g1", castles["e1h1"]);

        // Chess960 stores king-onto-rook; the king's destination is the alias.
        (dests, castles, _) = WebBoardState.LegalMoves(Position.FromFen("4k3/8/8/8/8/8/8/1K5R w H - 0 1"));
        Assert.Equal("b1h1", castles["b1g1"]);
        Assert.Contains("h1", dests["b1"]);

        // When the destination is also a plain king step, only the drag onto the rook castles.
        (_, castles, _) = WebBoardState.LegalMoves(Position.FromFen("4k3/8/8/8/8/8/8/5K1R w H - 0 1"));
        Assert.Empty(castles);
    }

    [Fact]
    public void Promotions_are_flagged()
    {
        var (_, _, promotions) = WebBoardState.LegalMoves(Position.FromFen("4k3/P7/8/8/8/8/8/4K3 w - - 0 1"));
        Assert.Equal(["a7a8"], promotions);
    }

    [Fact]
    public async Task Serves_the_page_only_for_valid_links()
    {
        var thread = await SaveGame(["e2e4"]);
        using var client = _factory.CreateClient();

        var page = await client.GetAsync($"/play/{Token(thread, Alice)}");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("chessground", await page.Content.ReadAsStringAsync());
        Assert.Equal("no-referrer", page.Headers.GetValues("Referrer-Policy").Single());

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/play/nonsense")).StatusCode);
    }

    [Fact]
    public async Task State_has_history_and_moves_only_for_the_player_to_move()
    {
        var thread = await SaveGame(["e2e4"]);
        using var client = _factory.CreateClient();

        var bob = (await client.GetFromJsonAsync<JsonObject>($"/play/{Token(thread, Bob)}/state"))!;
        Assert.Equal("black", bob["you"]!.GetValue<string>());
        Assert.True(bob["yourTurn"]!.GetValue<bool>());
        Assert.Equal(2, bob["plies"]!.AsArray().Count);
        Assert.Equal("e4", bob["plies"]![1]!["san"]!.GetValue<string>());
        Assert.Equal(["e2", "e4"], bob["plies"]![1]!["highlight"]!.AsArray().Select(s => s!.GetValue<string>()));
        Assert.Contains("e5", bob["dests"]!["e7"]!.AsArray().Select(s => s!.GetValue<string>()));

        var alice = (await client.GetFromJsonAsync<JsonObject>($"/play/{Token(thread, Alice)}/state"))!;
        Assert.False(alice["yourTurn"]!.GetValue<bool>());
        Assert.Null(alice["dests"]);
        Assert.Equal("ubob to move", alice["status"]!.GetValue<string>());

        var watcher = (await client.GetFromJsonAsync<JsonObject>($"/play/{Token(thread, null)}/state"))!;
        Assert.Null(watcher["you"]);
        Assert.Null(watcher["dests"]);

        var unchanged = await client.GetAsync($"/play/{Token(thread, Bob)}/state?v={Uri.EscapeDataString(bob["version"]!.GetValue<string>())}");
        Assert.Equal(HttpStatusCode.NoContent, unchanged.StatusCode);
    }

    [Fact]
    public async Task Moves_from_the_page_are_played()
    {
        var thread = await SaveGame(["e2e4"]);
        using var client = _factory.CreateClient();

        var response = await client.PostAsJsonAsync($"/play/{Token(thread, Bob)}/move", new { uci = "e7e5", ply = 1 });
        var result = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Null(result["error"]);
        Assert.StartsWith("rnbqkbnr/pppp1ppp/8/4p3/4P3/", result["fen"]!.GetValue<string>());

        var watcher = await client.PostAsJsonAsync($"/play/{Token(thread, null)}/move", new { uci = "g1f3", ply = 2 });
        Assert.Equal(HttpStatusCode.Forbidden, watcher.StatusCode);

        var junk = await client.PostAsJsonAsync($"/play/{Token(thread, Alice)}/move", new { uci = "castle", ply = 2 });
        Assert.Equal(HttpStatusCode.BadRequest, junk.StatusCode);
    }

    [Fact]
    public async Task Serves_theme_css_and_pieces()
    {
        using var client = _factory.CreateClient();
        var css = await client.GetStringAsync("/web/board.css?theme=blue&pieces=fantasy");
        Assert.Contains("pieces/fantasy/wK.svg", css);
        Assert.Contains("data:image/svg+xml;base64,", css);

        var piece = await client.GetAsync("/web/pieces/fantasy/wK.svg");
        Assert.Equal(HttpStatusCode.OK, piece.StatusCode);
        Assert.Equal("image/svg+xml", piece.Content.Headers.ContentType?.MediaType);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/web/pieces/fantasy/..%2Fsecret.svg")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/web/pieces/nope/wK.svg")).StatusCode);
    }

    private static string Token(string thread, string? user) => BoardLinks.Create(Secret, new BoardLink(Channel, thread, user));

    private async Task<string> SaveGame(List<string> moves)
    {
        var thread = $"{Random.Shared.Next(1_000_000)}.{Random.Shared.Next(1_000_000)}";
        var now = DateTimeOffset.UtcNow;
        await _factory.Services.GetRequiredService<IGameRepository>().SaveAsync(new GameRecord
        {
            ChannelId = Channel,
            ThreadTs = thread,
            ChallengerId = Alice,
            OpponentId = Bob,
            WhiteId = Alice,
            BlackId = Bob,
            State = GameState.Active,
            Moves = moves,
            CreatedAt = now,
            UpdatedAt = now,
        });
        return thread;
    }

    public sealed class Factory : WebApplicationFactory<Program>
    {
        private readonly string _db = Path.Combine(Path.GetTempPath(), $"chessbot-web-{Guid.NewGuid():N}.db");

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("Slack:SigningSecret", Secret);
            builder.UseSetting("Slack:BotToken", "xoxb-test");
            builder.UseSetting("ChessBot:DatabasePath", _db);
            builder.UseSetting("ChessBot:PublicBaseUrl", "https://chess.example.com");
            builder.ConfigureTestServices(services => services.AddSingleton<ISlackApi, FakeSlackApi>());
        }
    }
}
