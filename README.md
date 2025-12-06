# Voxta Discord Client

A Discord bot that connects to [Voxta](https://voxta.ai) for AI-powered text and voice conversations.

## Features

- **Text Chat**: Send messages to the bot and get AI responses
- **Voice Chat**: Join voice channels and have spoken conversations (WIP - see Known Issues)
- **Session Persistence**: Resumes the last chat session to maintain conversation history, memory, and actions
- **Single Session Architecture**: One Voxta session shared across all Discord interactions

## Requirements

- .NET 10.0 SDK (Windows)
- Voxta Server running locally (default: `http://127.0.0.1:5384`)
- Discord Bot Token
- `Voxta.Client.dll` and `Voxta.Model.dll` in the `libs/` folder

## Setup

### 1. Get Voxta Client Libraries

Copy from your Voxta installation:
```
libs/
  Voxta.Client.dll
  Voxta.Model.dll
```

### 2. Configure Discord Token

Create `appsettings.Development.json` (not committed to git):
```json
{
  "Discord": {
    "Token": "YOUR_DISCORD_BOT_TOKEN"
  }
}
```

Or set environment variable:
```bash
Discord__Token=YOUR_DISCORD_BOT_TOKEN
```

### 3. Build and Run

```bash
dotnet build
dotnet run
```

## Configuration (appsettings.json)

```json
{
  "Voxta": {
    "Client": {
      "Url": "http://127.0.0.1:5384"
    }
  },
  "Discord": {
    "Token": "",
    "CommandPrefix": "!voxta",
    "RespondToMentionsOnly": false,
    "StreamResponses": true,
    "MessageEditDelayMs": 1000,
    "DefaultCharacterId": null
  }
}
```

## Commands

| Command | Description |
|---------|-------------|
| `!voxta <message>` | Send a message to the AI |
| `!join` / `!voice` | Join your voice channel |
| `!leave` / `!disconnect` | Leave voice channel |

## Architecture

### Voxta Integration

- Uses WebSocket connection to Voxta hub (`/hub`)
- Authentication via device code flow (browser-based)
- Tokens stored securely using Windows DPAPI

### Session Management

**Critical**: Voxta requires `ClientSpeechPlaybackCompleteMessage` after each reply to signal readiness for the next message. Without this, subsequent messages won't get responses.

The client uses a **single global session** for all interactions:
1. On first message, checks `/api/chats` for existing chats
2. If found, sends `ClientResumeChatMessage` to resume (preserves history/memory)
3. If not found, sends `ClientStartChatMessage` to create new chat
4. All subsequent text and voice messages use the same session

### Audio Processing

- Discord audio: 48kHz stereo → converted to 16kHz mono for Voxta
- Voxta audio: fetched via HTTP, converted to 48kHz stereo for Discord
- Supports WAV, MP3, and OGG formats

## Known Issues / Quirks

### Voice 4006 Error
Discord voice connections frequently fail with error 4006 ("Session is no longer valid"). This is a known issue with DSharpPlus VoiceNext. Workarounds attempted:
- Longer delays after connection
- Existing connection cleanup before reconnect
- Multiple retry attempts

**Status**: Unresolved. Voice feature is experimental.

### Message Flow
Voxta uses a specific message flow:
1. `ServerChatStartingMessage` - Session ID assigned (use this, NOT `ServerChatStartedMessage`)
2. `ServerReplyStartMessage` - Reply beginning
3. `ServerReplyChunkMessage` - Text chunks (with optional `AudioUrl`)
4. `ServerReplyEndMessage` - Reply complete
5. **You MUST send `ClientSpeechPlaybackCompleteMessage`** - Signals ready for next message

### Audio WebSocket
- Audio input uses separate WebSocket: `/ws/audio/input/stream?sessionId={id}`
- No authentication required for audio WebSocket
- Must send audio specs as first message (JSON):
  ```json
  {"sampleRate": 16000, "channels": 1, "bufferMilliseconds": 30, "bitsPerSample": 16}
  ```

### Recording Control
Voxta sends `ServerRecordingRequestMessage` to enable/disable microphone input. Only send audio when recording is enabled.

## Dependencies

- [DSharpPlus](https://github.com/DSharpPlus/DSharpPlus) 4.5.1 - Discord API
- [DSharpPlus.VoiceNext](https://github.com/DSharpPlus/DSharpPlus) 4.5.1 - Voice support
- [NAudio](https://github.com/naudio/NAudio) 2.2.1 - Audio processing
- [NAudio.Vorbis](https://github.com/naudio/Vorbis) 1.5.0 - OGG support
- Microsoft.AspNetCore.SignalR.Client - Voxta WebSocket

## License

MIT
