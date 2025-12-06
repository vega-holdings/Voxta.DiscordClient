using DSharpPlus.Entities;
using Microsoft.Extensions.Logging;
using Voxta.Client;

namespace Voxta.DiscordClient;

public class DiscordChatSessionFactory
{
    private readonly ILoggerFactory _loggerFactory;

    public DiscordChatSessionFactory(ILoggerFactory loggerFactory)
    {
        _loggerFactory = loggerFactory;
    }

    public DiscordChatSession CreateSimple(
        IVoxtaWebsocketsClient voxtaClient,
        DiscordChannel channel,
        Guid sessionId,
        bool streamResponses,
        int messageEditDelayMs)
    {
        return new DiscordChatSession(
            voxtaClient,
            channel,
            sessionId,
            streamResponses,
            messageEditDelayMs,
            _loggerFactory.CreateLogger<DiscordChatSession>()
        );
    }
}
