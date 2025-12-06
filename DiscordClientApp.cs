using System.Collections.Concurrent;
using DSharpPlus;
using DSharpPlus.Entities;
using DSharpPlus.EventArgs;
using DSharpPlus.VoiceNext;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Voxta.Client;
using Voxta.Model;
using Voxta.Model.Shared;
using Voxta.Model.WebsocketMessages.ClientMessages;
using Voxta.Model.WebsocketMessages.ServerMessages;
using DiscordClientLib = DSharpPlus.DiscordClient;

namespace Voxta.DiscordClient;

public class DiscordClientApp : IAsyncDisposable
{
    private const string ClientName = "Voxta.DiscordClient";

    private readonly IVoxtaWebsocketsClientFactory _voxtaClientFactory;
    private readonly VoxtaTokenProvider _voxtaTokenProvider;
    private readonly IDeviceAuthorization _deviceAuthorization;
    private readonly ITokenStorage _tokenStorage;
    private readonly DiscordChatSessionFactory _sessionFactory;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _configuration;
    private readonly ILoggerFactory _loggerFactory;
    private readonly DiscordOptions _options;
    private readonly ILogger<DiscordClientApp> _logger;

    private DiscordClientLib? _discord;
    private VoiceNextExtension? _voiceNext;
    private IVoxtaWebsocketsClient? _voxtaClient;

    // Single global session - ONE chat for everything (text AND voice)
    private Guid? _globalSessionId;
    private Guid? _globalChatId;
    private DiscordChatSession? _globalChatSession;
    private TaskCompletionSource<Guid>? _pendingChatStart;

    // Voice sessions (by guild) - shares the same Voxta session
    private readonly ConcurrentDictionary<ulong, DiscordVoiceSession> _voiceSessions = new();

    // Track which channel started the session (for routing messages)
    private DiscordChannel? _primaryTextChannel;

    private CancellationToken _cancellationToken;
    private ServerWelcomeMessage? _welcomeMessage;

    public DiscordClientApp(
        IVoxtaWebsocketsClientFactory voxtaClientFactory,
        VoxtaTokenProvider voxtaTokenProvider,
        IDeviceAuthorization deviceAuthorization,
        ITokenStorage tokenStorage,
        DiscordChatSessionFactory sessionFactory,
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        ILoggerFactory loggerFactory,
        IOptions<DiscordOptions> options,
        ILogger<DiscordClientApp> logger)
    {
        _voxtaClientFactory = voxtaClientFactory;
        _voxtaTokenProvider = voxtaTokenProvider;
        _deviceAuthorization = deviceAuthorization;
        _tokenStorage = tokenStorage;
        _sessionFactory = sessionFactory;
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
        _loggerFactory = loggerFactory;
        _options = options.Value;
        _logger = logger;
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        _cancellationToken = cancellationToken;

        // Step 0: Validate Discord token
        if (string.IsNullOrWhiteSpace(_options.Token))
        {
            _logger.LogError("Discord bot token is not configured!");
            _logger.LogError("Please set your Discord bot token in one of these ways:");
            _logger.LogError("  1. Edit appsettings.json and set Discord.Token");
            _logger.LogError("  2. Set environment variable: Discord__Token=your_token");
            _logger.LogError("  3. Create appsettings.Development.json with your token");
            return;
        }

        // Step 1: Authenticate with Voxta
        if (!await AuthenticateWithVoxtaAsync(cancellationToken))
        {
            _logger.LogError("Failed to authenticate with Voxta server");
            return;
        }

        // Step 2: Connect to Voxta WebSocket
        _voxtaClient = CreateVoxtaClient();
        _voxtaClient.OnMessageReceived += OnVoxtaMessageReceived;
        _voxtaClient.OnError += OnVoxtaError;

        _logger.LogInformation("Connecting to Voxta server...");
        await _voxtaClient.ConnectAsync(cancellationToken);

        // Step 3: Create and connect Discord bot
        var discordConfig = new DiscordConfiguration
        {
            Token = _options.Token,
            TokenType = TokenType.Bot,
            Intents = DiscordIntents.Guilds
                    | DiscordIntents.GuildMessages
                    | DiscordIntents.DirectMessages
                    | DiscordIntents.MessageContents
                    | DiscordIntents.GuildVoiceStates,
            LoggerFactory = _loggerFactory,
            MinimumLogLevel = LogLevel.Warning
        };

        _discord = new DiscordClientLib(discordConfig);

        // Enable VoiceNext
        _voiceNext = _discord.UseVoiceNext(new VoiceNextConfiguration
        {
            AudioFormat = AudioFormat.Default,
            EnableIncoming = true
        });

        _discord.Ready += OnDiscordReady;
        _discord.MessageCreated += OnDiscordMessageCreated;

        _logger.LogInformation("Connecting to Discord...");
        await _discord.ConnectAsync();

        // Keep running until cancelled
        try
        {
            await Task.Delay(-1, cancellationToken);
        }
        catch (TaskCanceledException)
        {
            _logger.LogInformation("Shutting down...");
        }
    }

    private IVoxtaWebsocketsClient CreateVoxtaClient()
    {
        return _voxtaClientFactory.Create(
            new ClientAuthenticateMessage
            {
                Client = ClientName,
                ClientVersion = "1.0",
                Scope = [ClientScopes.AppRole],
                Capabilities = new ClientCapabilities
                {
                    // Enable audio for voice chat support
                    AudioOutput = AudioOutputClientCapabilities.Url,
                    AcceptedAudioContentTypes = ["audio/wav", "audio/mpeg"],
                    AudioInput = AudioInputClientCapabilities.WebSocketStream,
                    VisionCapture = VisionCaptureClientCapabilities.None,
                }
            },
            _voxtaTokenProvider
        );
    }

    /// <summary>
    /// Get the last chat ID from Voxta API (like the node app does)
    /// </summary>
    private async Task<Guid?> GetLastChatIdAsync()
    {
        try
        {
            var voxtaUrl = _configuration["Voxta:Client:Url"] ?? "http://127.0.0.1:5384";
            var client = _httpClientFactory.CreateClient();

            // Add auth header if we have a token
            if (_voxtaTokenProvider.Token != null)
            {
                client.DefaultRequestHeaders.Authorization =
                    new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _voxtaTokenProvider.Token);
            }

            var response = await client.GetAsync($"{voxtaUrl}/api/chats");
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Failed to get chats: {StatusCode}", response.StatusCode);
                return null;
            }

            var json = await response.Content.ReadAsStringAsync();
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var chats = doc.RootElement.GetProperty("chats");

            if (chats.GetArrayLength() > 0)
            {
                var firstChat = chats[0];
                var idStr = firstChat.GetProperty("id").GetString();
                if (Guid.TryParse(idStr, out var chatId))
                {
                    _logger.LogInformation("Found existing chat to resume: {ChatId}", chatId);
                    return chatId;
                }
            }

            _logger.LogInformation("No existing chats found, will create new chat");
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error getting last chat ID");
            return null;
        }
    }

    private async Task<bool> AuthenticateWithVoxtaAsync(CancellationToken cancellationToken)
    {
        var token = _tokenStorage.RetrieveToken();
        var tokenValid = await _deviceAuthorization.ValidateTokenAsync(token, cancellationToken);

        if (!tokenValid)
        {
            var deviceCode = await _deviceAuthorization.GetDeviceCodeAsync(ClientName, cancellationToken);

            _logger.LogWarning("Voxta authentication required!");
            Console.WriteLine("==============================");
            Console.WriteLine($"Code: {deviceCode.UserCode}");
            Console.WriteLine($"URL:  {deviceCode.VerificationUrl}");
            Console.WriteLine("==============================");
            Console.WriteLine("Waiting for browser authentication...");

            try
            {
                token = await _deviceAuthorization.WaitForTokenAsync(deviceCode, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Authentication failed");
                return false;
            }

            if (token == null) return false;

            _logger.LogInformation("Authentication successful!");
            _tokenStorage.SaveToken(token);
        }

        _voxtaTokenProvider.Token = token;
        return true;
    }

    private Task OnDiscordReady(DiscordClientLib sender, ReadyEventArgs e)
    {
        _logger.LogInformation("===========================================");
        _logger.LogInformation("Discord bot ready: {Username}", sender.CurrentUser.Username);
        _logger.LogInformation("Bot is in {GuildCount} server(s)", sender.Guilds.Count);
        foreach (var guild in sender.Guilds.Values)
        {
            _logger.LogInformation("  - {GuildName} ({GuildId})", guild.Name, guild.Id);
        }
        _logger.LogInformation("Listening for messages with prefix: {Prefix}", _options.CommandPrefix ?? "(none)");
        _logger.LogInformation("RespondToMentionsOnly: {Value}", _options.RespondToMentionsOnly);
        _logger.LogInformation("===========================================");
        return Task.CompletedTask;
    }

    private async Task OnDiscordMessageCreated(DiscordClientLib sender, MessageCreateEventArgs e)
    {
        // Ignore bots
        if (e.Author.IsBot) return;

        _logger.LogDebug("Received message from {User}: {Content}",
            e.Author.Username, e.Message.Content);

        // Handle voice commands first
        if (await TryHandleVoiceCommandAsync(e))
        {
            return;
        }

        // Check if we should respond to this message
        if (!ShouldRespond(e))
        {
            _logger.LogDebug("Ignoring message - doesn't match response criteria");
            return;
        }

        var content = GetMessageContent(e);
        if (string.IsNullOrWhiteSpace(content))
        {
            _logger.LogDebug("Ignoring message - content is empty after processing");
            return;
        }

        _logger.LogInformation("Processing message from {User} in {Channel}: {Content}",
            e.Author.Username, e.Channel.Name, content);

        try
        {
            // Get or create session for this channel
            var session = await GetOrCreateSessionAsync(e.Channel);
            if (session == null)
            {
                await e.Channel.SendMessageAsync("Failed to start chat session. Please try again.");
                return;
            }

            // Send message to Voxta
            await session.SendUserMessageAsync(content);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error handling Discord message");
            try
            {
                await e.Channel.SendMessageAsync($"Error: {ex.Message}");
            }
            catch
            {
                // Ignore errors sending error message
            }
        }
    }

    private async Task<bool> TryHandleVoiceCommandAsync(MessageCreateEventArgs e)
    {
        var content = e.Message.Content.Trim().ToLower();

        // Voice commands always use simple ! prefix
        if (content is "!join" or "!voice")
        {
            await HandleJoinVoiceAsync(e);
            return true;
        }

        if (content is "!leave" or "!disconnect")
        {
            await HandleLeaveVoiceAsync(e);
            return true;
        }

        return false;
    }

    private async Task HandleJoinVoiceAsync(MessageCreateEventArgs e)
    {
        if (e.Guild == null)
        {
            await e.Channel.SendMessageAsync("Voice commands only work in servers.");
            return;
        }

        var member = await e.Guild.GetMemberAsync(e.Author.Id);
        var voiceChannel = member?.VoiceState?.Channel;

        if (voiceChannel == null)
        {
            await e.Channel.SendMessageAsync("You must be in a voice channel to use this command.");
            return;
        }

        // Check if already in voice in this guild
        if (_voiceSessions.ContainsKey(e.Guild.Id))
        {
            await e.Channel.SendMessageAsync("Already in a voice channel. Use `!leave` first.");
            return;
        }

        try
        {
            await e.Channel.SendMessageAsync($"Joining voice channel: {voiceChannel.Name}");

            // Create voice session
            var voiceSession = await CreateVoiceSessionAsync(e.Channel, voiceChannel, e.Guild.Id);

            if (voiceSession != null)
            {
                await e.Channel.SendMessageAsync("Connected! I'm now listening and will respond with voice.");
            }
            else
            {
                await e.Channel.SendMessageAsync("Failed to connect to voice channel.");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error joining voice channel");
            await e.Channel.SendMessageAsync($"Error joining voice channel: {ex.Message}");
        }
    }

    private async Task HandleLeaveVoiceAsync(MessageCreateEventArgs e)
    {
        if (e.Guild == null)
        {
            await e.Channel.SendMessageAsync("Voice commands only work in servers.");
            return;
        }

        if (_voiceSessions.TryRemove(e.Guild.Id, out var session))
        {
            await session.DisposeAsync();
            await e.Channel.SendMessageAsync("Disconnected from voice channel.");
            _logger.LogInformation("Voice session disposed for guild {GuildId}", e.Guild.Id);
        }
        else
        {
            // Also try to disconnect VoiceNext directly in case state is out of sync
            var existingConnection = _voiceNext?.GetConnection(e.Guild);
            if (existingConnection != null)
            {
                existingConnection.Disconnect();
                await e.Channel.SendMessageAsync("Disconnected from voice channel (cleanup).");
                _logger.LogInformation("VoiceNext connection cleaned up for guild {GuildId}", e.Guild.Id);
            }
            else
            {
                await e.Channel.SendMessageAsync("Not currently in a voice channel.");
            }
        }
    }

    private async Task<DiscordVoiceSession?> CreateVoiceSessionAsync(
        DiscordChannel textChannel,
        DiscordChannel voiceChannel,
        ulong guildId)
    {
        if (_voxtaClient == null || _welcomeMessage == null || _voiceNext == null)
        {
            _logger.LogError("Voxta client or VoiceNext not connected");
            return null;
        }

        // Connect to voice with retries
        var voiceConnection = await ConnectToVoiceWithRetryAsync(voiceChannel, textChannel);
        if (voiceConnection == null)
        {
            return null;
        }

        // Ensure we have a global Voxta session (reuses existing if available)
        var sessionId = await EnsureGlobalSessionAsync(textChannel);
        if (sessionId == null)
        {
            _logger.LogError("Failed to get/create Voxta session");
            voiceConnection.Disconnect();
            return null;
        }

        // Create Voxta audio client
        var voxtaUrl = _configuration["Voxta:Client:Url"] ?? "http://127.0.0.1:5384";
        var audioClient = new VoxtaAudioClient(
            voxtaUrl,
            _loggerFactory.CreateLogger<VoxtaAudioClient>()
        );

        // Connect audio WebSocket for speech recognition (no auth needed)
        try
        {
            await audioClient.ConnectAsync(sessionId.Value, _cancellationToken);
            _logger.LogInformation("Audio WebSocket connected for speech recognition");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to connect audio WebSocket - voice input will not work");
        }

        // Create voice session using the SAME global sessionId
        var voiceSession = new DiscordVoiceSession(
            _voxtaClient,
            audioClient,
            textChannel,
            voiceConnection,
            sessionId.Value,
            voxtaUrl,
            _httpClientFactory,
            _loggerFactory.CreateLogger<DiscordVoiceSession>()
        );

        await voiceSession.StartAsync(_cancellationToken);

        _voiceSessions[guildId] = voiceSession;

        _logger.LogInformation("Voice session ready using global session: {SessionId}", sessionId.Value);

        return voiceSession;
    }

    private async Task<VoiceNextConnection?> ConnectToVoiceWithRetryAsync(
        DiscordChannel voiceChannel,
        DiscordChannel textChannel,
        int maxRetries = 3)
    {
        var retryDelays = new[] { 2000, 3000, 5000 }; // Longer delays for voice stability

        for (int attempt = 1; attempt <= maxRetries; attempt++)
        {
            _logger.LogInformation("Voice connection attempt {Attempt}/{MaxRetries} to {Channel}",
                attempt, maxRetries, voiceChannel.Name);

            VoiceNextConnection? connection = null;

            try
            {
                // Check if already connected to this guild and disconnect first
                var existingConnection = _voiceNext!.GetConnection(voiceChannel.Guild);
                if (existingConnection != null)
                {
                    _logger.LogInformation("Disconnecting existing voice connection first");
                    existingConnection.Disconnect();
                    await Task.Delay(1000, _cancellationToken); // Wait for cleanup
                }

                // Connect to voice - this returns after the connection is established
                _logger.LogInformation("Calling ConnectAsync...");
                connection = await _voiceNext.ConnectAsync(voiceChannel);
                _logger.LogInformation("ConnectAsync returned");

                // Wait for the connection to fully stabilize
                // The 4006 error often happens because we proceed too quickly
                await Task.Delay(2000, _cancellationToken);

                // Verify connection by getting transmit sink
                var sink = connection.GetTransmitSink();
                if (sink != null && connection.TargetChannel != null)
                {
                    _logger.LogInformation("Voice connection established and verified");
                    await textChannel.SendMessageAsync($"✓ Connected to voice channel: {voiceChannel.Name}");
                    return connection;
                }

                _logger.LogWarning("Voice connection not fully ready");
                try { connection.Disconnect(); } catch { }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Voice connection attempt {Attempt} failed: {Message}", attempt, ex.Message);
                try { connection?.Disconnect(); } catch { }
            }

            // Wait before retry (unless last attempt)
            if (attempt < maxRetries)
            {
                var delay = retryDelays[Math.Min(attempt - 1, retryDelays.Length - 1)];
                _logger.LogInformation("Waiting {Delay}ms before retry...", delay);
                await textChannel.SendMessageAsync($"Voice connection failed, retrying in {delay / 1000}s... (attempt {attempt}/{maxRetries})");
                await Task.Delay(delay, _cancellationToken);
            }
        }

        await textChannel.SendMessageAsync("❌ Failed to establish voice connection after multiple attempts. Discord voice may be having issues.");
        _logger.LogError("Failed to connect to voice after {MaxRetries} attempts", maxRetries);
        return null;
    }

    private bool ShouldRespond(MessageCreateEventArgs e)
    {
        // Always respond in DMs
        if (e.Channel.IsPrivate) return true;

        // Check for command prefix
        if (!string.IsNullOrEmpty(_options.CommandPrefix) &&
            e.Message.Content.StartsWith(_options.CommandPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Check for bot mention
        if (_options.RespondToMentionsOnly && _discord != null)
        {
            return e.MentionedUsers.Any(u => u.Id == _discord.CurrentUser.Id);
        }

        // Check for command prefix (default behavior)
        return !string.IsNullOrEmpty(_options.CommandPrefix) &&
               e.Message.Content.StartsWith(_options.CommandPrefix, StringComparison.OrdinalIgnoreCase);
    }

    private string GetMessageContent(MessageCreateEventArgs e)
    {
        var content = e.Message.Content;

        // Remove command prefix if present
        if (!string.IsNullOrEmpty(_options.CommandPrefix) &&
            content.StartsWith(_options.CommandPrefix, StringComparison.OrdinalIgnoreCase))
        {
            content = content[_options.CommandPrefix.Length..].TrimStart();
        }

        // Remove bot mention if present
        if (_discord != null)
        {
            var mentionString = $"<@{_discord.CurrentUser.Id}>";
            var mentionStringAlt = $"<@!{_discord.CurrentUser.Id}>";
            content = content.Replace(mentionString, "").Replace(mentionStringAlt, "").Trim();
        }

        return content;
    }

    /// <summary>
    /// Ensure we have a single global Voxta session.
    /// Uses resumeChat if a chatId exists, otherwise starts a new chat.
    /// All text and voice interactions share this ONE session.
    /// </summary>
    private async Task<Guid?> EnsureGlobalSessionAsync(DiscordChannel channel)
    {
        // If we already have a session, return it
        if (_globalSessionId.HasValue)
        {
            _logger.LogDebug("Reusing existing global session: {SessionId}", _globalSessionId.Value);
            _primaryTextChannel ??= channel;
            return _globalSessionId;
        }

        if (_voxtaClient == null || _welcomeMessage == null)
        {
            _logger.LogError("Voxta client not connected");
            return null;
        }

        // Determine character ID
        var characterId = _options.DefaultCharacterId ?? _welcomeMessage.Assistant?.Id;
        if (characterId == null)
        {
            _logger.LogError("No character configured and no default assistant available");
            return null;
        }

        // Create pending chat request
        _pendingChatStart = new TaskCompletionSource<Guid>();

        // Try to get last chat ID from API to resume
        var lastChatId = await GetLastChatIdAsync();

        if (lastChatId.HasValue)
        {
            // Resume existing chat - preserves history, memory, actions
            _logger.LogInformation("Resuming existing chat {ChatId}", lastChatId.Value);
            _globalChatId = lastChatId;

            _voxtaClient.Send(new ClientResumeChatMessage
            {
                ChatId = lastChatId.Value,
                Contexts =
                [
                    new()
                    {
                        Text = "{{char}} is chatting with {{user}} through Discord. Respond naturally."
                    }
                ],
            });
        }
        else
        {
            // Start new chat
            _logger.LogInformation("Starting new chat with character {CharacterId}", characterId);

            _voxtaClient.Send(new ClientStartChatMessage
            {
                CharacterId = characterId.Value,
                Contexts =
                [
                    new()
                    {
                        Text = "{{char}} is chatting with {{user}} through Discord. Respond naturally."
                    }
                ],
            });
        }

        // Wait for session ID
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            var sessionId = await _pendingChatStart.Task.WaitAsync(cts.Token);
            _globalSessionId = sessionId;
            _primaryTextChannel = channel;

            // Create the chat session wrapper for text messages
            _globalChatSession = _sessionFactory.CreateSimple(
                _voxtaClient,
                channel,
                sessionId,
                _options.StreamResponses,
                _options.MessageEditDelayMs
            );

            _logger.LogInformation("Global session established: {SessionId}, ChatId: {ChatId}",
                sessionId, _globalChatId);

            return sessionId;
        }
        catch (OperationCanceledException)
        {
            _logger.LogError("Timeout waiting for chat to start");
            _pendingChatStart = null;
            return null;
        }
    }

    /// <summary>
    /// Get or create the global chat session for text messages
    /// </summary>
    private async Task<DiscordChatSession?> GetOrCreateSessionAsync(DiscordChannel channel)
    {
        // Ensure global session exists
        var sessionId = await EnsureGlobalSessionAsync(channel);
        if (sessionId == null)
        {
            return null;
        }

        // Update primary channel if needed (route responses here)
        _primaryTextChannel = channel;

        // If session wrapper doesn't exist yet or channel changed, recreate it
        if (_globalChatSession == null)
        {
            _globalChatSession = _sessionFactory.CreateSimple(
                _voxtaClient!,
                channel,
                sessionId.Value,
                _options.StreamResponses,
                _options.MessageEditDelayMs
            );
        }

        return _globalChatSession;
    }

    private void OnVoxtaMessageReceived(object? sender, ServerMessage message)
    {
        switch (message)
        {
            case ServerWelcomeMessage welcomeMessage:
                _welcomeMessage = welcomeMessage;
                _logger.LogInformation("Connected to Voxta as {User}", welcomeMessage.User.Name);
                if (welcomeMessage.Assistant != null)
                {
                    _logger.LogInformation("Default assistant: {Assistant}", welcomeMessage.Assistant.Name);
                }
                break;

            case ServerChatSessionErrorMessage chatError:
                _logger.LogError("Chat session error: {Message}", chatError.Message);
                break;

            case ServerErrorMessage errorMessage:
                _logger.LogError("Voxta error: {Message} - {Details}",
                    errorMessage.Message, errorMessage.Details);
                break;

            case ServerAuthenticationRequiredMessage:
                _logger.LogError("Voxta authentication required - please create a profile in Voxta first");
                break;

            case ServerChatStartingMessage chatStarting:
                _logger.LogInformation("Chat starting: {SessionId}", chatStarting.SessionId);
                HandleChatStarting(chatStarting.SessionId);
                break;

            case ServerChatLoadingMessage:
                break;

            case ServerChatStartedMessage chatStarted:
                _logger.LogInformation("Chat started! SessionId: {SessionId}, ChatId: {ChatId}",
                    chatStarted.SessionId, chatStarted.ChatId);
                break;

            case ServerReplyGeneratingMessage:
                break;

            case ServerReplyStartMessage replyStart:
                GetSessionByVoxtaId(replyStart.SessionId)?.OnReplyStart(replyStart);
                GetVoiceSessionByVoxtaId(replyStart.SessionId)?.OnReplyStart(replyStart);
                break;

            case ServerReplyChunkMessage replyChunk:
                GetSessionByVoxtaId(replyChunk.SessionId)?.OnReplyChunk(replyChunk);
                GetVoiceSessionByVoxtaId(replyChunk.SessionId)?.OnReplyChunk(replyChunk);
                break;

            case ServerReplyEndMessage replyEnd:
                GetSessionByVoxtaId(replyEnd.SessionId)?.OnReplyEnd(replyEnd);
                GetVoiceSessionByVoxtaId(replyEnd.SessionId)?.OnReplyEnd(replyEnd);
                break;

            case ServerSpeechRecognitionPartialMessage:
                // Speech recognition partial - stop playback on all active voice sessions
                foreach (var voiceSession in _voiceSessions.Values)
                {
                    voiceSession.OnSpeechRecognitionPartial();
                }
                break;

            case ServerActionMessage actionMessage:
                GetSessionByVoxtaId(actionMessage.SessionId)?.OnAction(actionMessage);
                break;

            case ServerRecordingRequestMessage recordingRequest:
                // Voxta tells us when to enable/disable recording (mic input)
                _logger.LogInformation("Recording request: {Enabled} for session {SessionId}",
                    recordingRequest.Enabled, recordingRequest.SessionId);
                GetVoiceSessionByVoxtaId(recordingRequest.SessionId)?.OnRecordingRequest(recordingRequest.Enabled);
                break;

            // Ignored messages
            case ServerSpeechPlaybackStartMessage:
            case ServerSpeechPlaybackCompleteMessage:
            case ServerContextUpdatedMessage:
            case ServerMemoryUpdatedMessage:
            case ServerUpdatedMessage:
            case ServerRecordingStatusMessage:
            case ServerChatSessionsUpdatedMessage:
            case ServerChatFlowMessage:
            case ServerChatPausedMessage:
            case ServerChatParticipantsUpdatedMessage:
                break;

            default:
                _logger.LogDebug("Unhandled Voxta message: {Type}", message.GetType().Name);
                break;
        }
    }

    private void HandleChatStarting(Guid sessionId)
    {
        // Complete the pending global session request
        if (_pendingChatStart?.TrySetResult(sessionId) == true)
        {
            _logger.LogDebug("Global chat starting confirmed: {SessionId}", sessionId);
            return;
        }

        _logger.LogWarning("Received ChatStarting but no pending request found: {SessionId}", sessionId);
    }

    /// <summary>
    /// Get the global chat session if it matches the Voxta session ID
    /// </summary>
    private DiscordChatSession? GetSessionByVoxtaId(Guid sessionId)
    {
        // All messages use the global session
        if (_globalSessionId.HasValue && _globalSessionId.Value == sessionId)
        {
            return _globalChatSession;
        }
        return null;
    }

    /// <summary>
    /// Get a voice session by Voxta session ID (all share the global session)
    /// </summary>
    private DiscordVoiceSession? GetVoiceSessionByVoxtaId(Guid sessionId)
    {
        // All voice sessions use the global session ID
        if (_globalSessionId.HasValue && _globalSessionId.Value == sessionId)
        {
            // Return the first voice session (there should only be one per guild)
            foreach (var voiceSession in _voiceSessions.Values)
            {
                return voiceSession;
            }
        }
        return null;
    }

    private void OnVoxtaError(object? sender, Exception ex)
    {
        _logger.LogError(ex, "Voxta connection error");
    }

    public async ValueTask DisposeAsync()
    {
        // Dispose global text session
        _globalChatSession?.Dispose();
        _globalChatSession = null;

        // Dispose voice sessions
        foreach (var voiceSession in _voiceSessions.Values)
        {
            await voiceSession.DisposeAsync();
        }
        _voiceSessions.Clear();

        // Clear global session state
        _globalSessionId = null;
        _globalChatId = null;
        _primaryTextChannel = null;

        if (_voxtaClient != null)
        {
            _voxtaClient.OnMessageReceived -= OnVoxtaMessageReceived;
            _voxtaClient.OnError -= OnVoxtaError;
            await _voxtaClient.DisposeAsync();
        }

        if (_discord != null)
        {
            _discord.Ready -= OnDiscordReady;
            _discord.MessageCreated -= OnDiscordMessageCreated;
            await _discord.DisconnectAsync();
            _discord.Dispose();
        }

        GC.SuppressFinalize(this);
    }
}
