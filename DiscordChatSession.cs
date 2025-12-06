using DSharpPlus.Entities;
using Microsoft.Extensions.Logging;
using Voxta.Client;
using Voxta.Model.WebsocketMessages.ClientMessages;
using Voxta.Model.WebsocketMessages.ServerMessages;

// Note: For text-only chat, we still need to send ClientSpeechPlaybackCompleteMessage
// after each reply to signal that we're ready for the next message

namespace Voxta.DiscordClient;

public class DiscordChatSession : IDisposable
{
    private readonly IVoxtaWebsocketsClient _voxtaClient;
    private readonly DiscordChannel _channel;
    private readonly Guid _sessionId;
    private readonly bool _streamResponses;
    private readonly int _messageEditDelayMs;
    private readonly ILogger<DiscordChatSession> _logger;

    private DiscordMessage? _currentReplyMessage;
    private string _currentReplyText = "";
    private DateTime _lastEditTime = DateTime.MinValue;
    private bool _isGenerating;
    private readonly object _lock = new();
    private Timer? _editTimer;
    private Guid _currentMessageId;

    public Guid SessionId => _sessionId;

    public DiscordChatSession(
        IVoxtaWebsocketsClient voxtaClient,
        DiscordChannel channel,
        Guid sessionId,
        bool streamResponses,
        int messageEditDelayMs,
        ILogger<DiscordChatSession> logger)
    {
        _voxtaClient = voxtaClient;
        _channel = channel;
        _sessionId = sessionId;
        _streamResponses = streamResponses;
        _messageEditDelayMs = messageEditDelayMs;
        _logger = logger;
    }

    public Task SendUserMessageAsync(string text)
    {
        _logger.LogDebug("Sending user message to Voxta: {Text}", text);
        _voxtaClient.Send(new ClientSendMessage
        {
            SessionId = SessionId,
            Text = text,
            DoReply = true,
            DoUserActionInference = true,
            DoCharacterActionInference = false,
        });
        return Task.CompletedTask;
    }

    public void OnReplyStart(ServerReplyStartMessage message)
    {
        lock (_lock)
        {
            _isGenerating = true;
            _currentReplyText = "";
            _currentReplyMessage = null;
            _currentMessageId = message.MessageId;
        }

        _logger.LogDebug("Reply starting: {MessageId}", message.MessageId);
    }

    public void OnReplyChunk(ServerReplyChunkMessage message)
    {
        lock (_lock)
        {
            _currentReplyText += message.Text;
        }

        _logger.LogDebug("Reply chunk received: {Text}", message.Text);

        if (_streamResponses)
        {
            ScheduleMessageUpdate();
        }
    }

    public void OnReplyEnd(ServerReplyEndMessage message)
    {
        Guid messageId;
        lock (_lock)
        {
            _isGenerating = false;
            messageId = _currentMessageId;
        }

        // Cancel any pending edit timer
        _editTimer?.Dispose();
        _editTimer = null;

        // Send final message to Discord
        _ = SendOrUpdateDiscordMessageAsync(final: true);

        // Signal to Voxta that we've completed "playback" (even for text-only)
        // This is CRITICAL - Voxta waits for this before accepting new messages
        _voxtaClient.Send(new ClientSpeechPlaybackCompleteMessage
        {
            SessionId = _sessionId,
            MessageId = messageId
        });

        _logger.LogDebug("Reply complete and playback signaled: {MessageId}", message.MessageId);
    }

    public void OnAction(ServerActionMessage action)
    {
        _logger.LogInformation("Action received: {Action} (Layer: {Layer})",
            action.Value, action.Layer);
    }

    private void ScheduleMessageUpdate()
    {
        if (_editTimer != null) return;

        var timeSinceLastEdit = DateTime.UtcNow - _lastEditTime;
        var delay = Math.Max(0, _messageEditDelayMs - (int)timeSinceLastEdit.TotalMilliseconds);

        _editTimer = new Timer(_ =>
        {
            _editTimer?.Dispose();
            _editTimer = null;
            _ = SendOrUpdateDiscordMessageAsync(final: false);
        }, null, delay, Timeout.Infinite);
    }

    private async Task SendOrUpdateDiscordMessageAsync(bool final)
    {
        string textToSend;
        lock (_lock)
        {
            textToSend = _currentReplyText;
            if (string.IsNullOrEmpty(textToSend)) return;
        }

        // Add typing indicator if still generating
        if (!final && _isGenerating)
        {
            textToSend += " ...";
        }

        // Truncate if too long for Discord (2000 char limit)
        if (textToSend.Length > 1990)
        {
            textToSend = textToSend[..1990] + "...";
        }

        try
        {
            if (_currentReplyMessage == null)
            {
                // Send new message
                _logger.LogInformation("Sending Discord message: {Text}", textToSend);
                _currentReplyMessage = await _channel.SendMessageAsync(textToSend);
            }
            else if (_streamResponses)
            {
                // Edit existing message
                await _currentReplyMessage.ModifyAsync(textToSend);
                _logger.LogDebug("Updated Discord message: {Length} chars", textToSend.Length);
            }

            _lastEditTime = DateTime.UtcNow;
        }
        catch (DSharpPlus.Exceptions.RateLimitException)
        {
            _logger.LogWarning("Discord rate limited, will retry");
            // Schedule retry
            if (!final)
            {
                ScheduleMessageUpdate();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send/update Discord message");
        }
    }

    public void Dispose()
    {
        _editTimer?.Dispose();
        GC.SuppressFinalize(this);
    }
}
