# ClickyLocal

A voice-first AI companion for Windows that runs on your own PC. Hold a hotkey (or say "Hey Clicky"), ask a question, and Clicky looks at your screen, answers out loud, and points at things with an on-screen pointer. It can also act on the PC for you: open apps, use Chrome, set reminders, run research in the background, and more.

By default everything runs locally: the language model (Ollama), speech recognition (whisper.cpp) and the voice (Piper). You can optionally switch to any OpenAI-compatible online API.

> ClickyLocal is an independent project. It is inspired by the Clicky idea but is a separate code base.

## Features

**Talk to it**
- Push-to-talk: hold `Ctrl + Alt` (configurable: `Ctrl + Shift` or `Alt + Shift`). Hold the third modifier key as well to dictate (the speech is typed instead of answered).
- Wake word: say "Hey Clicky" to talk without a shortcut. The microphone is read on this PC only.
- Double-tap `Ctrl` to open a typing box.
- Spoken answers stream sentence by sentence, so speech starts before the full answer is ready.

**See and point**
- Takes a screenshot (all screens by default) and answers questions about it.
- Finds named controls through Windows UI Automation and points at them. For apps without accessible controls, it falls back to the vision model.
- A coloured buddy and pointer on screen show where to look.

**Act on the PC (tool-using agent)**
- Requests that ask Clicky to do something go to an agent that calls a fixed set of tools: apps and windows, keyboard and clipboard, system status, media playback, and shell commands.
- Read-only commands run without asking. Risky actions show an Allow / Deny panel first (can be turned off in settings).

**Chrome control**
- A small Chrome extension (`extension/`, "Clicky Local Bridge") lets Clicky search Google and read or use pages in your own Chrome.
- The extension talks only to Clicky on this PC (localhost). Both sides prove they share a secret before anything is allowed.
- Clicky never fills password or payment fields.

**Assistant tools**
- To-do list, reminders ("remind me at 5pm to send the report"), and a daily briefing.
- Background jobs (read-only research that runs while you do something else) and repeating routines.
- Memory: "remember that..." and "forget...", and standing preferences ("from now on, keep answers short").

**Learn from you (optional fine-tuning)**
- Clicky saves each question and answer on this PC (`%APPDATA%\ClickyLocal\traces\traces.jsonl`). Nothing is sent anywhere. Turn it off with `LearnFromChats` in `settings.json`.
- Say "good answer" or "that was wrong" after a reply to rate it. Good, rated answers can become training data.
- A separate training folder (not in this repo, so your chats stay private) turns the rated chats into a dataset and fine-tunes the local model with Unsloth, then loads it into Ollama. See [docs/LEARNING.md](docs/LEARNING.md).

**Instant commands and safety**
- Time, date, volume, mute, media keys, brightness, lock and "open <app>" run without the model.
- So do "scroll down", "page up", "next tab", "zoom in", "double click", "press control s", "type hello", "circle the search button", "again" and "a little more".
- Passwords, one-time codes, card numbers, CVV, Aadhaar, PAN, API keys and bearer tokens are masked before any model, log or memory sees them. In screenshots they are blacked out using the text recognition built into Windows. Text recognition can miss a line, so this is a safety net and not a guarantee.

**Control and privacy**
- Press `Esc` twice to stop the agent, background jobs, speech and any open question. On by default.
- Password manager windows are painted black in screenshots. On by default. Clicky recognises common ones by name, so an unusual one can be missed.
- Clicks, keys and typing that look like they send, delete, buy or close something ask first. The check reads button names and window titles, so it can miss one.
- Clicky does not type into password fields.
- Dry run: Clicky says and circles what it would do, and changes nothing. Off by default.
- One app only: name a program, and everything else is black in screenshots and out of reach for clicks and typing. Off by default.
- MCP server: another AI program can use Clicky through `ClickyLocal.exe --mcp`. Off by default. You allow each session on this PC.

**Online services (all off until you switch them on)**
- Free model router: an ordered list of OpenAI-compatible providers, then Ollama or the built-in AI.
- Gmail: unread, search, read, summarize and drafts. Sending a saved draft has its own switch and always shows Allow / Deny.
- Google Calendar: today, next event, a given day, "am I free at 5pm". Adding events has its own switch.
- Telegram bot: type or send voice notes from your phone. It is paired to one chat with a code.
- Discord bot: direct messages and voice messages, paired to one person with a code.

**Extras**
- Approve by voice ("yes" / "no") and "Clicky, stop".
- Action log, app usage ("what apps did I use today?"), morning brief, temporary-file cleanup and startup apps.

**Extend it**
- Skills (markdown files with a front-matter header), plugins, and MCP servers over standard input and output.
- Universal AI memory: reads saved conversations from other AI apps in a folder you choose. It is switched off automatically while the online API is in use, so old chats never leave the PC.

**Stays out of your way**
- Game mode: when a game or full-screen app is in front, Clicky frees the GPU, RAM and CPU used by the model and speech, then wakes up again afterwards.
- The interface is a pill at the top-centre of the screen. Hover over it to open a small resizable dashboard with Voice, Chat and Settings views.

## Requirements

| Needed | For |
|---|---|
| Windows 10 or 11 (64-bit) | The app (WPF and Windows Forms) |
| .NET 9 SDK | Building from source |
| [Ollama](https://ollama.com) | The local language model |
| Piper voice files | Offline speech (stored in `%APPDATA%\ClickyLocal\piper`) |
| whisper.cpp server and a `ggml-*.bin` model | Offline speech recognition |
| Google Chrome (optional) | The browser bridge extension |
| An OpenAI-compatible API key (optional) | The online engine |

The code finds the whisper.cpp server and models next to Clicky's Piper folder, with an OpenWhispr install as a fallback. See `WhisperServer.cs` and `PiperTts.cs`.

## Build and run

```powershell
dotnet build -c Release
.\bin\Release\net9.0-windows10.0.19041.0\ClickyLocal.exe
```

A developer check runs one research job without the interface and writes the result to `selftest.txt`:

```powershell
.\bin\Release\net9.0-windows10.0.19041.0\ClickyLocal.exe --selftest-job "your topic"
```

Checks that need no model (run from the project folder): `eval:redact`, `eval:instant`, `eval:screen`, `eval:router`, `eval:voice`, `eval:pages`, `eval:platform`, `eval:discord` (runs a fake Discord on this PC).

```powershell
.\bin\Release\net9.0-windows10.0.19041.0\ClickyLocal.exe --selftest-job eval:redact
```

## Set up the online features

**Google.** In Google Cloud Console: create a project, enable the Gmail API and the Google Calendar API, set up the OAuth consent screen, and create an OAuth client of type *Desktop app*. Set the publishing status to *In production*, because in *Testing* the sign-in expires after 7 days. Paste the client ID and secret in Settings > Connections, then press Connect. Google shows an "unverified app" warning for your own client.

**Telegram.** Create a bot with @BotFather, paste the token in Settings > Connections, switch the bot on, then send the shown `/start 123456` to your bot.

**Discord.** At discord.com/developers/applications, create an application, open *Bot* and copy the token. Under *OAuth2 > URL Generator*, pick the `bot` scope and add the bot to a server of your own, so you can message it. Paste the token in Settings > Connections, switch the bot on, then send the shown `pair 123456` to the bot in a direct message. No privileged intents are needed.

**Router.** Paste an NVIDIA (build.nvidia.com) and/or OpenRouter key in Settings > Connections and switch the router on. Model names on free tiers change, so edit them there if one stops working.

Only one copy of the app runs at a time (a named mutex).

## Install the Chrome extension

1. Start ClickyLocal once. It copies the extension next to its data and writes the port and secret into its config.
2. Open `chrome://extensions` and turn on Developer mode.
3. Choose **Load unpacked** and select the extension folder (or this repo's `extension/` folder).

## Settings

Settings live in `%APPDATA%\ClickyLocal\settings.json` and are edited in the app. Main defaults:

| Setting | Default |
|---|---|
| Engine | built-in AI |
| Instant commands, hide secrets | on |
| Stop with Esc twice, black out password managers | on |
| Dry run, one app only, MCP server | off |
| Router, Gmail, Calendar, Telegram, Discord, voice control, action log, app usage, morning brief, cleanup | off |
| Local model | `qwen3.5:4b` at `http://localhost:11434` |
| Online API base URL | `https://integrate.api.nvidia.com/v1` |
| Online model | `deepseek-ai/deepseek-v4.1-flash` |
| Voice | `en_US-lessac-medium` |
| Hotkey | `Ctrl+Alt` |
| Browser bridge port | `47821` |
| Ask before risky actions | on |
| Game mode (auto) | on |
| Wake word | on |

The online API key is stored encrypted for your Windows user (DPAPI), never as plain text. The universal-memory path defaults to `D:\AI Memory`. Change it in settings if your folder is elsewhere.

## Privacy

- Local by default: model, speech recognition and voice all run on this PC.
- With the online API selected, Clicky asks before sending a page's text or clipboard online, and screenshots are sent only if you turn on API vision.
- The Chrome bridge listens only on this PC.
- A debug log is kept in `%APPDATA%\ClickyLocal\debug.log` (on by default, can be turned off). Secrets are masked in it.
- API keys, the Google client secret and refresh token, the Telegram and Discord tokens and the Chrome bridge token are encrypted with DPAPI. The Chrome extension's own `config.json` holds a copy of its token, because the extension has to read it.
- With the router, questions go to the providers you listed. Mail and calendar text reach an online model only if you switch that on.
- With Telegram on, your messages, voice notes and Clicky's replies pass through Telegram's servers.
- With Discord on, the same is true for Discord's servers.

## Project layout

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for what each source file does.

```
ClickyLocal/
├── Program.cs            Entry point and wiring
├── Companion.cs          Main brain: routes each request
├── NotchWindow.cs        Top-centre pill and dashboard
├── SettingsPages.cs      Settings screens
├── extension/            Chrome extension (Manifest V3)
└── docs/                 Architecture notes
```

## Tech stack

C# on .NET 9 · WPF + Windows Forms · NAudio · System.Speech (fallback voice) · Ollama · whisper.cpp · Piper · Chrome Manifest V3 extension · Model Context Protocol (stdio)

## Status

Personal project. No license has been chosen yet, so all rights are reserved by default. Ideas and patterns ported from Open Ultron are credited in [NOTICE](NOTICE), and so are those from Freefall.
