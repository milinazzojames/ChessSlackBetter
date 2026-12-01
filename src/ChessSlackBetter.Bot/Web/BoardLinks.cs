using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace ChessSlackBetter.Bot.Web;

/// <summary>Who a web board link is for: a game, and the player it lets move (null for a watch-only link).</summary>
public sealed record BoardLink(string ChannelId, string ThreadTs, string? UserId);

/// <summary>
/// Signed links to the web board at <c>/play/{token}</c>. The token carries the game and the player and is signed
/// with <see cref="ChessBotOptions.LinkSecret"/>, so only the bot can mint one. Anyone holding a player's link can
/// move for them, which is why the bot hands links out in messages only that player can see.
/// </summary>
public static class BoardLinks
{
    private const int MacBytes = 16;

    public static string Url(string publicBaseUrl, string secret, BoardLink link) =>
        $"{publicBaseUrl.TrimEnd('/')}/play/{Create(secret, link)}";

    public static string Create(string secret, BoardLink link)
    {
        var payload = Encoding.UTF8.GetBytes($"{link.ChannelId}|{link.ThreadTs}|{link.UserId}");
        return $"{Base64Url.EncodeToString(payload)}.{Base64Url.EncodeToString(Mac(secret, payload))}";
    }

    public static BoardLink? Read(string secret, string token)
    {
        var dot = token.IndexOf('.');
        if (dot <= 0)
        {
            return null;
        }

        try
        {
            var payload = Base64Url.DecodeFromChars(token.AsSpan(0, dot));
            var mac = Base64Url.DecodeFromChars(token.AsSpan(dot + 1));
            if (!CryptographicOperations.FixedTimeEquals(mac, Mac(secret, payload)))
            {
                return null;
            }

            var parts = Encoding.UTF8.GetString(payload).Split('|');
            return parts.Length == 3 && parts[0].Length > 0 && parts[1].Length > 0
                ? new BoardLink(parts[0], parts[1], parts[2].Length == 0 ? null : parts[2])
                : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static byte[] Mac(string secret, byte[] payload)
    {
        // A key of its own, derived from the secret, so a link MAC can never double as anything else signed with it.
        var key = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), "chessbot-web-board"u8);
        return HMACSHA256.HashData(key, payload)[..MacBytes];
    }
}
