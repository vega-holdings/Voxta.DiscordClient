using System.Collections.Concurrent;
using DSharpPlus.Entities;
using DSharpPlus.VoiceNext;
using DSharpPlus.VoiceNext.EventArgs;
using Microsoft.Extensions.Logging;
using NAudio.Wave;
using Voxta.Client;
using Voxta.Model.WebsocketMessages.ClientMessages;
using Voxta.Model.WebsocketMessages.ServerMessages;

namespace Voxta.DiscordClient;

/// <summary>
/// Manages a voice session between Discord and Voxta using DSharpPlus VoiceNext
/// </summary>
public class DiscordVoiceSession : IAsyncDisposable
{
    private readonly IVoxtaWebsocketsClient _voxtaClient;
    private readonly VoxtaAudioClient _audioClient;
    private readonly DiscordChannel _textChannel;
    private readonly VoiceNextConnection _voiceConnection;
    private readonly Guid _sessionId;
    private readonly ILogger<DiscordVoiceSession> _logger;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly string _voxtaBaseUrl;

    private VoiceTransmitSink? _transmitSink;
    private CancellationTokenSource? _cts;

    private readonly ConcurrentQueue<AudioChunk> _audioQueue = new();
    private readonly SemaphoreSlim _playbackLock = new(1, 1);
    private bool _isPlaying;
    private Guid _currentMessageId;

    public Guid SessionId => _sessionId;

    private record AudioChunk(string MessageId, string AudioUrl);

    public DiscordVoiceSession(
        IVoxtaWebsocketsClient voxtaClient,
        VoxtaAudioClient audioClient,
        DiscordChannel textChannel,
        VoiceNextConnection voiceConnection,
        Guid sessionId,
        string voxtaBaseUrl,
        IHttpClientFactory httpClientFactory,
        ILogger<DiscordVoiceSession> logger)
    {
        _voxtaClient = voxtaClient;
        _audioClient = audioClient;
        _textChannel = textChannel;
        _voiceConnection = voiceConnection;
        _sessionId = sessionId;
        _voxtaBaseUrl = voxtaBaseUrl.TrimEnd('/');
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        // Get the transmit sink for sending audio
        _transmitSink = _voiceConnection.GetTransmitSink();

        _logger.LogInformation("Voice session started for channel, transmit sink ready");

        // Subscribe to incoming voice
        _voiceConnection.VoiceReceived += OnVoiceReceived;

        return Task.CompletedTask;
    }

    private async Task OnVoiceReceived(VoiceNextConnection connection, VoiceReceiveEventArgs e)
    {
        // Forward user audio to Voxta for speech recognition
        // VoiceNext provides PCM audio at 48kHz stereo 16-bit
        // Voxta expects 16kHz mono 16-bit
        try
        {
            // Convert 48kHz stereo to 16kHz mono
            var convertedData = ConvertTo16kHzMono(e.PcmData.ToArray());
            await _audioClient.SendAudioAsync(convertedData, _cts?.Token ?? CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error forwarding voice to Voxta");
        }
    }

    private static byte[] ConvertTo16kHzMono(byte[] stereo48kHz)
    {
        // Input: 48kHz stereo 16-bit (4 bytes per sample pair)
        // Output: 16kHz mono 16-bit (2 bytes per sample)
        // Downsample by factor of 3 (48000 / 16000 = 3)

        var inputSamples = stereo48kHz.Length / 4; // Number of stereo sample pairs
        var outputSamples = inputSamples / 3;      // Downsample by 3
        var outputData = new byte[outputSamples * 2];

        for (int i = 0, o = 0; i < inputSamples - 2 && o < outputSamples; i += 3, o++)
        {
            // Take every 3rd sample, average left and right channels
            var byteOffset = i * 4;

            // Average 3 consecutive stereo samples for better quality
            long sum = 0;
            for (int k = 0; k < 3 && byteOffset + k * 4 + 3 < stereo48kHz.Length; k++)
            {
                var offset = byteOffset + k * 4;
                var left = BitConverter.ToInt16(stereo48kHz, offset);
                var right = BitConverter.ToInt16(stereo48kHz, offset + 2);
                sum += (left + right) / 2;
            }

            var mono = (short)(sum / 3);
            var monoBytes = BitConverter.GetBytes(mono);
            outputData[o * 2] = monoBytes[0];
            outputData[o * 2 + 1] = monoBytes[1];
        }

        return outputData;
    }

    public void OnReplyChunk(ServerReplyChunkMessage chunk)
    {
        // Queue audio for playback if URL is available
        if (!string.IsNullOrEmpty(chunk.AudioUrl))
        {
            _audioQueue.Enqueue(new AudioChunk(chunk.MessageId.ToString(), chunk.AudioUrl));
            _ = ProcessAudioQueueAsync();
        }
    }

    public void OnReplyStart(ServerReplyStartMessage message)
    {
        _currentMessageId = message.MessageId;
        _logger.LogDebug("Reply started: {MessageId}", message.MessageId);
    }

    public void OnReplyEnd(ServerReplyEndMessage message)
    {
        _logger.LogDebug("Reply ended: {MessageId}", message.MessageId);

        // Signal to Voxta that playback is complete
        // This is CRITICAL - Voxta waits for this before accepting new messages
        _voxtaClient.Send(new ClientSpeechPlaybackCompleteMessage
        {
            SessionId = _sessionId,
            MessageId = _currentMessageId
        });

        _logger.LogDebug("Signaled playback complete for: {MessageId}", _currentMessageId);
    }

    public void OnSpeechRecognitionPartial()
    {
        // User is speaking - stop current playback (interruption)
        StopPlayback();
    }

    public void OnRecordingRequest(bool enabled)
    {
        // Voxta tells us when to enable/disable recording
        _audioClient.SetRecordingEnabled(enabled);
    }

    public void StopPlayback()
    {
        if (_isPlaying)
        {
            _logger.LogDebug("Stopping playback due to interruption");
            // Clear the queue
            while (_audioQueue.TryDequeue(out _)) { }
        }
    }

    private async Task ProcessAudioQueueAsync()
    {
        if (!await _playbackLock.WaitAsync(0)) return; // Already processing

        try
        {
            _isPlaying = true;

            while (_audioQueue.TryDequeue(out var chunk))
            {
                if (_cts?.Token.IsCancellationRequested ?? true) break;

                await PlayAudioFromUrlAsync(chunk.AudioUrl);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing audio queue");
        }
        finally
        {
            _isPlaying = false;
            _playbackLock.Release();
        }
    }

    private async Task PlayAudioFromUrlAsync(string url)
    {
        if (_transmitSink == null) return;

        // Handle relative URLs by prepending base URL
        var fullUrl = url;
        if (url.StartsWith("/"))
        {
            fullUrl = _voxtaBaseUrl + url;
        }
        else if (!url.StartsWith("http://") && !url.StartsWith("https://"))
        {
            fullUrl = _voxtaBaseUrl + "/" + url;
        }

        _logger.LogDebug("Playing audio from: {Url}", fullUrl);

        try
        {
            var client = _httpClientFactory.CreateClient();
            using var response = await client.GetAsync(fullUrl, _cts?.Token ?? CancellationToken.None);
            response.EnsureSuccessStatusCode();

            // Copy to memory stream for processing
            using var ms = new MemoryStream();
            await response.Content.CopyToAsync(ms, _cts?.Token ?? CancellationToken.None);
            ms.Position = 0;

            // Check content type from response headers
            var contentType = response.Content.Headers.ContentType?.MediaType ?? "";
            _logger.LogDebug("Audio content type: {ContentType}, size: {Size} bytes", contentType, ms.Length);

            // Detect format from magic bytes if content-type doesn't help
            var format = DetectAudioFormat(ms, contentType);
            ms.Position = 0;

            _logger.LogDebug("Detected audio format: {Format}", format);

            switch (format)
            {
                case AudioFormat.Wav:
                    await PlayWavAsync(ms);
                    break;
                case AudioFormat.Mp3:
                    await PlayMp3Async(ms);
                    break;
                case AudioFormat.Ogg:
                    await PlayOggAsync(ms);
                    break;
                default:
                    _logger.LogWarning("Unknown audio format, trying MP3 as fallback");
                    await PlayMp3Async(ms);
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error playing audio from URL: {Url}", fullUrl);
        }
    }

    private enum AudioFormat { Unknown, Wav, Mp3, Ogg }

    private AudioFormat DetectAudioFormat(Stream stream, string contentType)
    {
        // Check content type first
        if (contentType.Contains("wav")) return AudioFormat.Wav;
        if (contentType.Contains("mpeg") || contentType.Contains("mp3")) return AudioFormat.Mp3;
        if (contentType.Contains("ogg") || contentType.Contains("opus")) return AudioFormat.Ogg;

        // Check magic bytes
        var header = new byte[12];
        var bytesRead = stream.Read(header, 0, 12);
        if (bytesRead < 4) return AudioFormat.Unknown;

        // WAV: starts with "RIFF"
        if (header[0] == 'R' && header[1] == 'I' && header[2] == 'F' && header[3] == 'F')
            return AudioFormat.Wav;

        // MP3: starts with ID3 tag or sync bytes (0xFF 0xFB/0xFA/0xF3/0xF2)
        if ((header[0] == 'I' && header[1] == 'D' && header[2] == '3') ||
            (header[0] == 0xFF && (header[1] & 0xE0) == 0xE0))
            return AudioFormat.Mp3;

        // OGG: starts with "OggS"
        if (header[0] == 'O' && header[1] == 'g' && header[2] == 'g' && header[3] == 'S')
            return AudioFormat.Ogg;

        return AudioFormat.Unknown;
    }

    private async Task PlayWavAsync(Stream stream)
    {
        try
        {
            using var reader = new WaveFileReader(stream);
            await PlayWaveProviderAsync(reader);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error playing WAV audio");
        }
    }

    private async Task PlayMp3Async(Stream stream)
    {
        try
        {
            using var reader = new Mp3FileReader(stream);
            await PlayWaveProviderAsync(reader);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error playing MP3 audio");
        }
    }

    private async Task PlayOggAsync(Stream stream)
    {
        try
        {
            // Use NAudio.Vorbis for OGG/Vorbis playback
            using var reader = new NAudio.Vorbis.VorbisWaveReader(stream);
            await PlayWaveProviderAsync(reader);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error playing OGG audio");
        }
    }

    private async Task PlayWaveProviderAsync(WaveStream reader)
    {
        if (_transmitSink == null) return;

        // VoiceNext expects 48kHz stereo 16-bit PCM
        var targetFormat = new WaveFormat(48000, 16, 2);

        IWaveProvider provider = reader;

        // Resample if needed
        if (reader.WaveFormat.SampleRate != 48000 || reader.WaveFormat.Channels != 2)
        {
            provider = new MediaFoundationResampler(reader, targetFormat);
        }

        // VoiceNext expects 20ms frames of audio
        // 48000 Hz * 2 channels * 2 bytes * 0.02s = 3840 bytes
        var buffer = new byte[3840];
        int bytesRead;

        while ((bytesRead = provider.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (_cts?.Token.IsCancellationRequested ?? true) break;
            if (!_isPlaying) break; // Interrupted

            // Write to VoiceNext transmit sink
            await _transmitSink.WriteAsync(buffer.AsMemory(0, bytesRead), _cts?.Token ?? CancellationToken.None);
        }

        // Flush the sink
        await _transmitSink.FlushAsync(_cts?.Token ?? CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        _cts?.Cancel();

        _voiceConnection.VoiceReceived -= OnVoiceReceived;

        // Disconnect from voice
        _voiceConnection.Disconnect();

        await _audioClient.DisposeAsync();
        _cts?.Dispose();
        _playbackLock.Dispose();

        _logger.LogInformation("Voice session disposed");

        GC.SuppressFinalize(this);
    }
}
