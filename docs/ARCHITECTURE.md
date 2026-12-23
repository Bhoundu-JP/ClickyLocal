# ClickyLocal architecture

C# source files in the project root, plus a Chrome extension.

## Request flow

1. **Input** arrives from the push-to-talk hook (`KeyboardHook`), the wake word (`WakeWord`), or the typing box in the notch.
2. **Speech to text**: `Audio` records the microphone and `WhisperServer` (whisper.cpp) transcribes it offline.
3. **Routing** in `Companion`:
   - "remember" and "forget" are handled directly, without the model.
   - To-do, reminder, briefing, job and routine requests are handled by `Assistant` and `Jobs`.
   - Requests to act on the PC, or that need live facts, go to `PcAgent` (tool-using agent).
   - Everything else is a screen question: `ScreenGrab` captures the screen, `LocalVisionClient` asks the model, and `UiLocator` finds the control to point at.
4. **Model engine**: `OllamaServer` starts and loads the local model. `ApiChat` translates to and from any OpenAI-compatible API, so the rest of the code uses one request format.
5. **Output**: each finished sentence is shown in `NotchWindow` and spoken by `PiperTts` (fallback: Windows voice). `OverlayWindow` shows the buddy and the pointer.

## Files

| File | Role |
|---|---|
| `Program.cs` | Starts everything, wires the parts together, `--selftest-job` developer check |
| `Companion.cs` | Routes requests, speaks, handles memory phrases and confirmation |
| `PcAgent.cs` | Tool-calling loop, tool definitions, risk approval |
| `LocalVisionClient.cs` | Model calls: streaming answers, pixel grounding, splitting "show me X then Y" |
| `ApiChat.cs` | OpenAI-compatible chat client, converts replies to the Ollama shape |
| `OllamaServer.cs` | Starts Ollama, installs and loads the model, frees memory on exit |
| `WhisperServer.cs` | Runs the whisper.cpp server for offline transcription |
| `PiperTts.cs` | Offline neural voice, streams audio while it is generated |
| `Audio.cs` | Microphone recording and playback (NAudio) |
| `WakeWord.cs` | "Hey Clicky" detection |
| `KeyboardHook.cs` | Push-to-talk, double-tap Ctrl, dictation modifier; self-heals a dropped hook |
| `ScreenGrab.cs` | Screenshots of one or all screens |
| `UiLocator.cs` | Finds controls through Windows UI Automation |
| `OverlayWindow.cs` | Buddy and pointer drawn over the screen |
| `NotchWindow.cs` | The pill and its Voice, Chat, Settings and Confirm views |
| `SettingsPages.cs` | All settings screens |
| `Settings.cs` | Settings model, JSON file, encrypted API key |
| `Assistant.cs` | To-do list, reminders (natural-language times), daily briefing |
| `Jobs.cs` | Background research jobs and repeating routines (read-only tools only) |
| `Extras.cs` | Memory, skills, plugins, MCP client, universal AI memory |
| `BrowserBridge.cs` | Local socket server that the Chrome extension connects to |
| `BrowserTools.cs` | Browser actions the agent can call |
| `SystemTools.cs` | System status, apps, media and shell helpers |
| `GameMode.cs` | Detects full-screen games and pauses the heavy engines |
| `Native.cs` | Win32 interop |
| `extension/` | Manifest V3 extension: `background.js`, `popup.html`, `popup.js` |
| `ModelGateway.cs` | The one way to a model: redacts, then sends; the free router with fallback |
| `Redactor.cs` | Secret masking, DPAPI helper, the redacted debug log |
| `ScreenRedactor.cs` | Blacks out secrets in screenshots using Windows text recognition |
| `Instant.cs` | Commands that need no model, volume, brightness, lock |
| `AgentTools.cs` | Agent tools for the newer features and their safety checks |
| `Google.cs` | OAuth sign-in, Gmail, Calendar and their spoken commands |
| `TelegramBot.cs` | Long-polling bot, pairing, voice notes, remote approval |
| `DiscordBot.cs` | Gateway connection, pairing, voice messages, remote approval |
| `Activity.cs` | Action log and app usage |
| `Maintenance.cs` | Temporary-file cleanup and startup apps |
| `SettingsPagesMore.cs` | The Features and Connections pages |
| `EvalChecks.cs` | Developer checks, cases in `eval/` |
| `EvalSafety.cs` | Checks for the stop key, risk rules, hidden windows, real input and the MCP server |
| `Safety.cs` | `Panic` (stop key), `Risk` (what asks first), `ScreenPrivacy` (what may be seen) |
| `BuiltinTools.cs` | Gives the built-in AI its tools through the prompt, because its chat template has no tool support |
| `Input.cs` | Sends mouse and keyboard input, marked as Clicky's own |
| `Desktop.cs` | Shared steps for acting on the screen: check the app, find the control, act |
| `ClickyMcpServer.cs` | MCP server on stdio and its Allow / Deny window |

## Safety design

- **Approval**: risky agent actions wait up to one minute for Allow or Deny in the notch.
- **Background jobs** may use only tools that do not change the PC.
- **Browser bridge**: localhost only, mutual shared-secret proof, no password or payment fields.
- **Plugins**: tools from a plugin ask once per plugin before they run.
- **Memory files**: only files inside the memory folder can be opened.
- **Keys and tokens**: encrypted with Windows DPAPI for the current user.
- **Redaction**: every model request passes `ModelGateway`, which masks secrets first.
- **Outside text**: after mail, calendar or web text is read, actions on the PC need approval.
- **Discord**: the same rules as Telegram, in direct messages only.
- **Telegram**: one paired chat only. Actions from the phone need approval on the PC, or a button in Telegram when the PC is locked.

- **Stop key**: `Panic.Token` is linked into every agent run. Esc twice cancels it, releases held keys and answers No to any open question. Clicky's own Esc presses do not count.
- **Interface thread**: it owns the keyboard hook, so input and waits run on other threads. Otherwise the stop key would not be seen.
- **Risk rules**: they work on control names, key combinations and window titles. They reduce mistakes. They are not a security boundary.
- **MCP server and `--cli`**: they never approve anything themselves. No answer within a minute means No.

## Known limits

- Routines and reminders run only while Clicky is open. Runs missed while it was closed are skipped.
- A small local model points less accurately in apps without accessible controls (for example Blender).
- Windows only.
