using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Voxta.DiscordClient;

/// <summary>
/// WebSocket client for streaming audio to Voxta's speech recognition
/// </summary>
public class VoxtaAudioClient : IAsyncDisposable
{
    private readonly string _baseUrl;
    private readonly ILogger<VoxtaAudioClient> _logger;
    private ClientWebSocket? _webSocket;
    private CancellationTokenSource? _cts;
    private bool _isRecordingEnabled;

    public bool IsConnected => _webSocket?.State == WebSocketState.Open;
    public bool IsRecordingEnabled => _isRecordingEnabled;

    public VoxtaAudioClient(string baseUrl, ILogger<VoxtaAudioClient> logger)
    {
        _baseUrl = baseUrl.Replace("http://", "ws://").Replace("https://", "wss://");
        _logger = logger;
    }

    /// <summary>
    /// Connect to Voxta audio input WebSocket (no auth needed)
    /// </summary>
    public async Task ConnectAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        if (_webSocket != null)
        {
            await DisconnectAsync();
        }

        _webSocket = new ClientWebSocket();
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        var url = $"{_baseUrl}/ws/audio/input/stream?sessionId={sessionId}";
        _logger.LogInformation("Connecting to Voxta audio WebSocket: {Url}", url);

        try
        {
            await _webSocket.ConnectAsync(new Uri(url), _cts.Token);
            _logger.LogInformation("Connected to Voxta audio WebSocket");

            // Send audio configuration - Voxta expects 16kHz mono
            var config = new
            {
                sampleRate = 16000,
                channels = 1,
                bufferMilliseconds = 30,
                bitsPerSample = 16
            };

            var configJson = JsonSerializer.Serialize(config);
            _logger.LogInformation("Sending audio specs: {Specs}", configJson);

            var configBytes = Encoding.UTF8.GetBytes(configJson);
            await _webSocket.SendAsync(configBytes, WebSocketMessageType.Text, true, _cts.Token);
            _logger.LogDebug("Sent audio config to Voxta");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to connect to Voxta audio WebSocket");
            throw;
        }
    }

    /// <summary>
    /// Enable or disable recording (called when Voxta sends recordingRequest)
    /// </summary>
    public void SetRecordingEnabled(bool enabled)
    {
        _isRecordingEnabled = enabled;
        _logger.LogInformation("Recording {State}", enabled ? "ENABLED" : "DISABLED");
    }

    /// <summary>
    /// Send audio data to Voxta (only if recording is enabled)
    /// Audio should already be 16kHz mono 16-bit PCM
    /// </summary>
    public async Task SendAudioAsync(byte[] audioData, CancellationToken cancellationToken)
    {
        if (!_isRecordingEnabled)
        {
            return; // Silently skip - recording not enabled
        }

        if (_webSocket?.State != WebSocketState.Open)
        {
            _logger.LogWarning("Cannot send audio: WebSocket not connected");
            return;
        }

        try
        {
            await _webSocket.SendAsync(audioData, WebSocketMessageType.Binary, true, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error sending audio to Voxta");
        }
    }

    public async Task DisconnectAsync()
    {
        if (_webSocket == null) return;

        _isRecordingEnabled = false;

        try
        {
            if (_webSocket.State == WebSocketState.Open)
            {
                await _webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Disconnecting", CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error closing audio WebSocket");
        }
        finally
        {
            _webSocket.Dispose();
            _webSocket = null;
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync();
        GC.SuppressFinalize(this);
    }
}
