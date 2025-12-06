namespace Voxta.DiscordClient;

public class DiscordOptions
{
    public string? Token { get; init; }

    public Guid? DefaultCharacterId { get; init; }

    public string? CommandPrefix { get; init; } = "!voxta";

    public bool RespondToMentionsOnly { get; init; } = false;

    public bool StreamResponses { get; init; } = true;

    public int MessageEditDelayMs { get; init; } = 500;
}
